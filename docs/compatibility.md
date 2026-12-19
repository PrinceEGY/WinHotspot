# Compatibility and evidence

| Target | Hardware-free evidence | Live evidence |
|---|---|---|
| .NET 8, Windows SDK 19041 | Local package restore and validation | Pending |
| .NET 10, Windows SDK 26100 | Same package, controller and fake publisher tests | Pending |
| Windows x64 self-contained CLI | JSONL smoke suite and subprocess examples | Pending |
| Windows x64 framework-dependent CLI | Requires .NET 10, local discovery and simulation | Pending |
| Windows ARM64 self-contained CLI | Cross-published on x64 | Pending |
| Full-trust MSIX and AppContainer | No packaging test | Pending |

The runtime floor is Windows build 19041. It is a project target, not a support claim for every Windows release or driver. The WinRT adapter is isolated behind an internal publisher backend. Automated checks never exercise that adapter. Desktop hosts are the primary deployment target. AppContainer restrictions on the global event can prevent startup even with networking capabilities.

A historical single-phone Intel AC 3165 experiment motivated acquiring and closing blocked retries. It provides no two-phone, physical capacity or contemporary driver guarantee. Record new evidence using the [manual checklist](validation.md).

## CLI deployment

Release archives use untrimmed builds. The CLI uses source-generated JSON metadata and embeds the v1 command catalog. An experimental trimmed x64 build passed offline discovery and simulation, but the linker reported IL2104 for both Microsoft.Windows.SDK.NET and WinRT.Runtime. The simulator bypasses these native calls. Keep trimming disabled until the warnings are resolved and the published executable passes Windows hardware checks. Native AOT has not been validated.

## Operational limits

The software limit counts admitted handles. Pending requests are bounded to 16 per identity and 256 per owner. Excess callbacks increment connectionErrors and can be untracked at the radio level. During a cooldown an acquisition already in progress remains rejected after natural expiry. Explicit unblock lifts that rejection. Queued requests from an old cooldown do not initiate new acquisitions once eligible again.

Acquisition requests cancellation after 30 seconds. An acquisition still outstanding five seconds later initiates owner shutdown. The shutdown deadline bounds reporting, not native execution. Inspect the final counters even when the reason is disposed. After an unconfirmed stop, avoid immediately replacing the owner.

Deadlines use the runtime's monotonic Environment.TickCount64. Sleep accounting can differ by runtime. Timers wake for scheduled releases. Block expiry is checked lazily. Under churn, the controller trims inactive records in batches once the table reaches 256 entries. Active policies, links and pending operations are preserved.

The Python client defaults to a 1 MiB reply cap and permits a larger max_line_bytes. A transport error invalidates the pipe. Start a fresh session explicitly. The Node.js example needs Node 20 or later and always simulates. Python and PowerShell require an explicit live flag for network use.
