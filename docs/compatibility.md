# Compatibility and evidence

| Target | Hardware-free evidence | Live evidence |
|---|---|---|
| .NET 8, Windows SDK 19041 | Local package restore and validation | Pending |
| .NET 10, Windows SDK 26100 | Same package, controller and fake publisher tests | Pending |
| Windows x64 self-contained CLI | JSONL smoke suite and subprocess examples | Two phones on Intel AC 3165, see below |
| Windows x64 framework-dependent CLI | Requires .NET 10, local discovery and simulation | Pending |
| Windows ARM64 self-contained CLI | Cross-published on x64 | Pending |
| Full-trust MSIX and AppContainer | No packaging test | Pending |

The runtime floor is Windows build 19041. It is a project target, not a support claim for every Windows release or driver. The WinRT adapter is isolated behind an internal publisher backend. Automated checks never exercise that adapter. Desktop hosts are the primary deployment target. AppContainer restrictions on the global event can prevent startup even with networking capabilities.

## Two-phone transfer test

On 2026-12-20, the self-contained x64 CLI at `a0d9af5` ran on Windows build 26200 with an Intel Dual Band Wireless-AC 3165, driver 19.51.50.2. A Galaxy S22 Ultra and Galaxy S24 Ultra joined with a software limit of two. Exact phone OS builds were not recorded. A separate read-only capacity probe on this PC returned 10 Mobile AP clients. Only two simultaneous clients were exercised.

Both phone browsers repeatedly fetched 64 KiB HTTP responses over the local network. Each verified length and checksum, then echoed a per-response token in the next request after a 150 ms delay. The table counts acknowledgments from the other phone in the first 10 seconds after each disconnect or the full 12 seconds of the block. Gaps are the largest browser-reported intervals between successful downloads in each window.

| Target and action | Other phone acknowledgments | Other phone failed requests | Largest gap on other phone |
|---|---:|---:|---:|
| A disconnect | 56 | 0 | 219 ms |
| B disconnect | 51 | 0 | 265 ms |
| A disconnect | 56 | 0 | 201 ms |
| B disconnect | 32 | 0 | 1,278 ms |
| A block for 12 seconds | 69 | 0 | 199 ms |
| B disconnect | 52 | 0 | 279 ms |
| A disconnect | 56 | 0 | 200 ms |

A and B identify the first and second phones to join. The other phone kept its session in all seven windows. A 14-second comparison interval with no command had gaps up to 265 ms. The cause of the 1,278 ms gap is unknown. Each ordinary disconnect interrupted the target's transfers for roughly 2.4–3.8 seconds between successful downloads and produced a new session. Shutdown reported zero connection and close errors.

The temporary endpoint accepted traffic only from currently tracked addresses. This test measures continuity on the other phone. It cannot establish whether packets crossed during a blocked retry, prove radio disassociation, or measure physical slot recovery. Repeat using the [manual checklist](validation.md) before generalizing to other configurations.

## Group owner discovery

On 2026-12-30, a development x64 CLI on Windows build 26200 with an Intel Wi-Fi 7 BE200 (driver 24.10.0.4) reported a ready group owner on channel 149 before a phone joined. The port exposed a GUID, preferred IPv4 address, IPv4 and IPv6 indexes and a scoped IPv6 link-local address. The frequency query was inconclusive, so band was null. Discovery reported an active Direct interface while hosting and no active Direct interface after stop.

The phone could not see the SSID on channels 153 or 149. No driver settings were changed. This run verified local interface reporting and cleanup only. Peer address reporting and traffic require a successful join.

## CLI deployment

Release archives use untrimmed builds. The CLI uses source-generated JSON metadata and embeds the v1 command catalog. An experimental trimmed x64 build passed offline discovery and simulation, but the linker reported IL2104 for both Microsoft.Windows.SDK.NET and WinRT.Runtime. The simulator bypasses these native calls. Keep trimming disabled until the warnings are resolved and the published executable passes Windows hardware checks. Native AOT has not been validated.

## Operational limits

The software limit counts admitted handles. Pending requests are bounded to 16 per identity and 256 per owner. Excess callbacks increment connectionErrors and can be untracked at the radio level. During a cooldown an acquisition already in progress remains rejected after natural expiry. Explicit unblock lifts that rejection. Queued requests from an old cooldown do not initiate new acquisitions once eligible again.

Acquisition requests cancellation after 30 seconds. An acquisition still outstanding five seconds later initiates owner shutdown. The shutdown deadline bounds reporting, not native execution. Inspect the final counters even when the reason is disposed. After an unconfirmed stop, avoid immediately replacing the owner.

Deadlines use the runtime's monotonic Environment.TickCount64. Sleep accounting can differ by runtime. Timers wake for scheduled releases and cooldown expiry. Under churn, the controller trims inactive records in batches once the table reaches 256 entries. Active policies, links and pending operations are preserved.

The Python client defaults to a 1 MiB reply cap and permits a larger max_line_bytes. A transport error invalidates the pipe. Start a fresh session explicitly. The Node.js example needs Node 20 or later and always simulates. Python and PowerShell require an explicit live flag for network use.
