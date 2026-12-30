# WinHotspot CLI contract v1

Run `WinHotspot.Cli.exe describe` to get commands, flags, session fields, limits and exits without calling Windows networking. Use `capabilities --json` for a live read-only probe. For steering a real AP, see [manual checks](validation.md).

## Responses

Use strict UTF-8 with LF or CRLF. An optional BOM is accepted only at the beginning of stdin. Session requests are limited to 65,536 bytes excluding the initial BOM and line terminator. An oversized line is drained and returns invalid_argument. Invalid UTF-8 or unpaired Unicode surrogates return invalid_json. Snapshot replies can be larger than requests when many offline policies are active. Each ordinary command with `--json` emits one line. `describe` and `session` always use JSON. Examples of complete envelopes follow.

```json
{"v":1,"ok":true,"data":{"state":"closed","connectionErrors":0,"closeErrors":0}}
{"v":1,"ok":false,"error":{"code":"stale_session","message":"Connection is no longer active.","exit":4}}
```

Branch on `ok` and `error.code`. An error requires a nonempty string `code`, a string `message` and an integer `exit`. Discard a malformed response and its session. Ignore unknown response fields. Ordinary exit codes match `error.exit`.

| Exit | Meaning | Codes |
|---|---|---|
| 0 | Success or orderly session EOF | |
| 2 | Usage or input | invalid_argument, invalid_json, invalid_version |
| 3 | Feature or access unavailable | unsupported, access_denied |
| 4 | State conflict | busy, closed, no_unique_client, stale_session, stale_policy, unknown_device, scheduled |
| 5 | Backend failure | publisher_failed, operation_failed, timeout |
| 130 | Interrupted | cancelled |

## Discovery

The four top-level commands are `help`, `describe`, `capabilities` and `session`. Use `describe` for the offline contract. The session operations `start`, `status` and `stop` require the same long-running owner process.

Run `WinHotspot.Cli.exe help schedule` for a single operation. Add `--json` to receive its schema under `data`. This is the same object as `describe` returns under `data.schemas.operations.schedule`. The following PowerShell example inspects the contract and runs its complete offline example.

```powershell
$cli = './WinHotspot.Cli.exe'
$contract = (& $cli describe | ConvertFrom-Json).data
$contract.schemas.operations.schedule
$contract.session.simulationExample | ForEach-Object { $_ | ConvertTo-Json -Compress } |
    & $cli session --simulate
```

For automated callers, check `protocolVersion` before launching a session. The operation's `request` lists fields in addition to `v` and `op`. In `session.fields`, a trailing `?` marks optional keys. Omit the marker on the wire. Resolve `response` against `schemas.responses` and check `simulationOnly` before generating a request. Older v1 binaries may omit summaries, topic help and examples.

`capabilities --json` reads `windowsVersion`, `managedPublisherApi`, `tetheringActive` and `directInterfaceActive`. The last two flags are nullable. True indicates observed tethering (including a transition) or a connected Wi-Fi Direct group owner or client with a preferred IPv4 address. The probe queries [WLAN operation mode and state](https://learn.microsoft.com/en-us/windows/win32/api/wlanapi/ne-wlanapi-wlan_intf_opcode) by interface GUID, including virtual ports absent from station enumeration. Station addresses and adapter descriptions do not select an AP. Null means unknown. Startup rejects observed conflicts and can proceed when a check is inconclusive. Only a live start can confirm that the adapter and driver accept the publisher.

The optional `reportedMaxMobileApClients` field is a positive integer or null. It reports the Windows `P2P Max Mobile AP Clients` value for a single WLAN interface. The probe runs the system `netsh wlan show wirelesscapabilities` with a three-second wait budget. Missing tools, restricted hosts, unrecognized output (including localized labels), multiple interfaces and zero or invalid counts produce null. Older executables may omit the field.

Treat this as a diagnostic hint. It does not measure available slots or verify how many legacy clients can transfer data at once. Neither startup nor admission uses this probe. The offline `describe` contract still reports physical capacity as unknown.

**Upgrading from preview.3 or earlier.** The Windows Mobile Hotspot control commands and C# types have been removed. Replace `MobileHotspot.Discover()` with `ManagedHotspot.Discover()` for publisher checks. Profile and adapter lists are no longer returned. The managed session wire format stays at v1.

## Managed subprocess

Launch **one** child with `session`, redirect stdin and stdout privately, send one JSON object per line, flush and read one reply before sending the next. Send `start` first. Keep stdin open for the lifetime of the AP. No network control socket, prompt or startup banner. Do not log requests. Handle a terminal publisher failure or EOF even between commands. A request error returns an error envelope and the session usually remains usable. The process exit code describes the owner lifecycle. After a timeout discard the pipe and close the child before starting another. The owner allows 30 seconds for the Started event and 10 seconds for cleanup. Allow additional time for native startup calls. The examples use 45-second request timeouts. After a timeout or cancellation, never replay a mutation automatically. Create a fresh owner and start again. A terminal publisher_failed with message stop_failed means teardown failed or ran past its deadline. Exit 130 means cancellation.

Every request requires numeric `v` equal to 1 and a case-sensitive `op`. Unknown or duplicate fields fail. Use null or omit limit at startup for automatic capacity. Positive integer limits count admitted handles. Lowering the limit preserves existing clients and closes new arrivals until room is available.

| op | Additional fields | Result |
|---|---|---|
| start | ssid, passphrase, optional limit | Start autonomous legacy AP |
| status | | Snapshot |
| lookup | address | Current client record with a non-null `sessionId` and canonical IPv4 address. Requires stable membership and two consistent readings of all active endpoints. |
| wait | afterRevision, timeoutMs | One reply with `revision` and `changed`. See [monitoring](#monitoring). |
| disconnect | sessionId | Close once, clear schedule, allow rejoining |
| block | sessionId, seconds | Close the current handle and attempt to close each retry during the cooldown |
| schedule | sessionId, graceSeconds, optional blockSeconds | Release after grace, then optionally block. Rejects duplicates with `scheduled`. |
| reschedule | sessionId, policyId, graceSeconds, optional blockSeconds | Atomically replace a pending schedule for the current session and matching `policyId`, rotating `policyId`. Invalid or stale requests leave the old timer intact. |
| cancel, unblock | deviceId, optional policyId | Clear a pending release or block, conditionally if policyId is provided |
| policy | limit | Positive integer or null |
| stop | | Dispose, reply with closed state and exit |

Use canonical dotted-decimal IPv4 addresses or `::ffff:` followed by canonical IPv4. Leading zeros, shortened forms and hexadecimal input fail. Lookup reads the current handles and rechecks the matching endpoint. Missing endpoint information on any active link, membership changes or an ambiguous address can produce `no_unique_client`. Skip the mutation in that case. Endpoint observations cannot authenticate a phone.

To change a pending schedule, capture its `sessionId` and `policyId`. Send both with `reschedule`. The new grace starts at replacement time. Specify the desired `blockSeconds` again, even to keep the same cooldown. Success creates a new policy ID. A validation error or mismatched ID leaves the existing timer alone. An expired session returns `stale_session`. A missing or replaced schedule on a current session returns `stale_policy`. Never cancel first to make room for a replacement.

To cancel a specific policy, send `deviceId` and `policyId` with `cancel` or `unblock`. The same policy ID covers grace and the subsequent block. An expired or replaced policy returns `stale_policy` for a retained device. A forgotten idle device returns `unknown_device`. Omitting the ID clears whichever policy is active at execution time. Check `describe` for operation and field support on older v1 binaries. Never retry without the condition.

Durations are integer seconds from 1 to 86400. For schedule and reschedule, omitted or zero blockSeconds means disconnect only. Grace follows the same Windows device identity across early departure and rejoin. Mutations require the current connection's opaque sessionId, except cancellation by publisher-local deviceId. No durable identifiers. Capture sessionId when associating work with a connection. Never resolve an old IP again to perform a delayed action.

### Monitoring

Most successful session replies contain a snapshot with `state`, `revision`, `limit`, `clientCount`, `hostAddress`, `apInterface`, `connectionErrors`, `closeErrors` and `devices`. The exceptions are `lookup`, `wait` and `stop`. Older v1 binaries may omit new fields and return only `sessionId` from `lookup`.

Send `{"v":1,"op":"wait","afterRevision":0,"timeoutMs":5000}` with the last snapshot's revision in place of zero. Use a nonnegative 64-bit integer and a timeout of 1–30000 ms. A different revision returns immediately. A normal timeout returns `changed: false` and the current revision. Keep the transport deadline longer. The serialized pipe cannot handle another command, including `stop`, until this reply arrives. Choose a short wait when mutations need low latency. Simulation waits in real time and only `advance` moves the simulated clock.

When `changed` is true, read `status` and compare its active session IDs with the previous set. Apply join policies only to new IDs. This avoids reapplying a cancelled policy to the same session. Several changes can coalesce and short-lived sessions can disappear between reads. Managed changes include joins, departures, limit changes, scheduled releases, retry closes and cooldown expiry. Refresh `status` separately for DHCP, MAC, interface and channel changes or countdown display.

A device record contains `deviceId`, `sessionId`, `address`, `macAddress`, `policyId`, `graceSeconds`, `blockSeconds` and `retryCloses`. Offline records with pending timers have null session and addresses. Retry counts measure close attempts and can reset after idle eviction. Stop returns the closed state and final error counts. Check actual connectivity separately.

`macAddress` is a nullable, colon-separated [Wi-Fi Direct interface address](https://learn.microsoft.com/en-us/windows/win32/properties/props-system-devices-wifidirect-interfaceaddress) from the current request's device information. It may arrive later, be unavailable on legacy peers, differ from the device’s permanent address or change between connections. Treat it as sensitive diagnostic data. Never use it as authentication, a persistent key or a mutation target.

### AP interface

A live snapshot can include `apInterface` independently of the publisher's `state`. Simulation and a closed controller have no interface observation. Check a fresh sample before binding or reusing a listener.

| `apInterface.state` | Observation |
|---|---|
| `pending` | Waiting for a group owner or a preferred IPv4 address. |
| `ready` | A group owner and usable local IPv4 address were observed. Check visibility and service reachability separately. |
| `lost` | A previously identified owner is gone. Its address and metadata have been cleared. The caller decides how to recover. |
| `unknown` | The query failed or available evidence is ambiguous. Recheck before acting. |

`id` is the interface GUID. `ipv4Index` and `ipv6Index` are family-specific. `linkLocalAddress` includes the IPv6 scope when available. These fields can be null. A current local client endpoint takes precedence over a pre-client `hostAddress` hint. Only a unique group owner can supply a hint. A different GUID after loss needs corroboration from a current endpoint. Never cache an index across resets.

`channel` comes from the current group owner. `band` requires a recognized single-link frequency because channel numbers overlap. Either may be null. Discovery and `capabilities` report `bandSelectionSupported: false`. The [Wi-Fi Direct publisher leaves channel selection to the driver](https://learn.microsoft.com/en-us/answers/questions/1069655/winrt-wifidirect-band-selection). There is no band option on `start`. WinHotspot never changes adapter preferences.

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

## Troubleshooting

| Symptom or code | How to respond |
|---|---|
| No response | Write and flush a complete line including LF. Check for EOF and a terminal error. Set a deadline and discard a timed-out pipe. |
| `invalid_json`, `invalid_version` or `invalid_argument` | Send one UTF-8 object with numeric `v: 1`. Check case, required keys, types and size with `help <operation>` and `describe`. Never log the original line. |
| `closed` or the hotspot disappears after start | Keep the same child and stdin open. A one-shot pipeline reaches EOF and shuts down the owner. |
| `busy` | For an existing session, use `policy` to change the limit. For a new owner, check other owners and Windows hotspot conflicts. Wait for cleanup before retrying. |
| `unsupported` or `access_denied` | Check Windows build, publisher availability, host permissions and packaging. A working desktop host can have different permissions from a packaged app. |
| `no_unique_client` or `stale_session` | Skip the mutation. Capture a fresh session only on a new client event. Never look up the historical IP again for the old action. |
| `scheduled`, `stale_policy` or `unknown_device` | Refresh status for display. Cancel only a known matching policy. Never drop a failed policy condition to force success. |
| `publisher_failed`, `timeout`, `operation_failed` or `cancelled` | Check the owner outcome, process exit and cleanup. Do not replay a mutation. After `stop_failed`, native cleanup can still be running. |
| `publisher_failed` with `error.reason` equal to `radio_unavailable` | Windows explicitly reported [RadioNotAvailable](https://learn.microsoft.com/en-us/uwp/api/windows.devices.wifidirect.wifidirecterror). Check the radio and host policy. Other failures do not establish that Wi-Fi is off. |
| Running but invisible to a phone | Check `apInterface.state` and `channel`. A client may be unable to use the chosen channel. A ready local port does not confirm visibility. |
| Numeric IPv4 works but DNS or sign-in fails | The standalone Windows SharedAccess allocator can omit DHCP Option 6 (DNS servers). Inspect the client's lease. A gateway and `hostAddress` cannot confirm DNS provisioning. The group owner can also be absent from ICS enumeration, even when elevated. DNS advertisements, probe responses and redirects belong to the host application. |
| Phone appears connected during a block | Retry closure is reactive. Check traffic independently and enforce authorization in your application. |
| Numeric capacity is missing | A null or absent diagnostic leaves automatic admission available. See Discovery above. |

### Migrating from the prototype bridge

Replace the old managed flag with `session`. Add v=1 to each command and unwrap data or error. Rename password to passphrase. Read hostAddress from status when available. Replace the numeric device number and external run identifier with deviceId scoped to this subprocess. Replace the old per-connection key with sessionId from lookup or status. Replace the old check-in operation with schedule on that captured sessionId and rename grace/block to graceSeconds/blockSeconds. Use policy with null for automatic. Keep application-specific decisions and network services in the calling program. Close stdin on launcher exit.
