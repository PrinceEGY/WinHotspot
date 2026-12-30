# Use WinHotspot from Python

The Python 3.9+ client runs a separate Windows CLI process. It uses only the standard library at runtime. Get the CLI and Python wheel from [GitHub Releases](https://github.com/PrinceEGY/WinHotspot/releases) when available. Extract the matching Windows ZIP and pass the executable path to the client. The wheel contains only the wrapper, license and package metadata.

From a directory containing the wheel and extracted CLI, install with `python -m pip install ./winhotspot-0.1.0-py3-none-any.whl` and set `$cli = (Resolve-Path ./WinHotspot.Cli.exe).Path` in PowerShell. Continue with the asyncio example below using that same Python interpreter.

## First run without Wi-Fi

For a source checkout, build the [CLI](https://github.com/PrinceEGY/WinHotspot#try-it-without-touching-the-radio) or use a compatible v1 executable. From the repository root in PowerShell, create a new environment and run the installed module against a simulated session.

```powershell
$cli = (Resolve-Path './artifacts/win-x64/WinHotspot.Cli.exe').Path
python -m venv .venv
./.venv/Scripts/python.exe -m pip install .
./.venv/Scripts/python.exe -I examples/session.py --exe $cli
```

The example prints a snapshot with zero admitted clients, one pending cooldown and one retry close. The `-I` switch prevents the copy next to the example from shadowing the installed module. For a quick run directly from source, use `python examples/session.py --exe $cli`.

## Integrate with asyncio

Save this as `demo.py` and run `./.venv/Scripts/python.exe demo.py $cli`. The example uses a simulated clock. It detects a new session, looks up that client, changes a scheduled release and cancels the replacement.

```python
import asyncio
import sys

from winhotspot import WinHotspotClient


async def main(executable):
    async with WinHotspotClient(executable=executable, simulate=True) as owner:
        snapshot = await owner.start("Demo", "fixture-only", limit=2)
        seen_sessions = {d["sessionId"] for d in snapshot["devices"] if d["sessionId"]}

        await owner.join("phone", "192.0.2.2")
        waited = await owner.wait(snapshot["revision"], timeout_ms=5000)
        if waited["changed"]:
            snapshot = await owner.status()
            active = {d["sessionId"] for d in snapshot["devices"] if d["sessionId"]}
            new_joins = active - seen_sessions
            seen_sessions = active
            print("new joins:", len(new_joins))

        client = await owner.lookup("192.0.2.2")
        session = client["sessionId"]
        scheduled = await owner.schedule(session, grace_seconds=5, block_seconds=30)
        policy_id = next(d["policyId"] for d in scheduled["devices"] if d["sessionId"] == session)
        rescheduled = await owner.reschedule(session, policy_id, grace_seconds=10, block_seconds=15)
        rotated_id = next(d["policyId"] for d in rescheduled["devices"] if d["sessionId"] == session)
        await owner.cancel(client["deviceId"], rotated_id)
        await owner.policy(None)
        print((await owner.status())["clientCount"])
        print(await owner.stop())


asyncio.run(main(sys.argv[1]))
```

Expect `new joins: 1`, a count of one, and a closed result with both error counters at zero. In a running event loop, await the coroutine directly.

## Live use and recovery

- Live hosting requires Windows and a compatible adapter. To try it deliberately, run `python examples/session.py --exe $cli --live`. The example prompts privately for the passphrase. In an application set `simulate=False` and remove the simulated `join`, `leave` and `advance` calls. Never reuse the demo passphrase.
- You can construct the client before `asyncio.run()`. Open, use and close it on one event loop. The wrapper serializes exchanges. Use `await owner.policy(2)` or `await owner.policy(None)` to change admission while running. Read the final counters from `stop()` when you need shutdown diagnostics.
- `await owner.lookup(address)` returns the current client record, including `sessionId` and optional `macAddress`. Keep the captured session ID for delayed work. Use `await owner.reschedule(session_id, policy_id, grace_seconds, block_seconds)` to replace a pending schedule and save the replacement policy ID. Check `HotspotRequestError.code` and skip stale actions. The optional `reason` can indicate `radio_unavailable`.
- Use `result = await owner.wait(snapshot["revision"], timeout_ms=5000)` to wait for managed changes, including cooldown expiry. Choose 1–30000 ms. Other exchanges queue behind this request. By default the transport allows at least 15 seconds beyond a valid wait. An explicit `timeout` overrides that allowance. If `result["changed"]` is true, read `await owner.status()` and compare active session IDs. Refresh separately to check `apInterface` and address changes.
- On `HotspotTransportError` (including `HotspotTimeoutError`), cancellation of an in-flight exchange or a terminal publisher failure, discard stale IDs and explicitly start a fresh session. A timed-out operation might have succeeded. Never replay it automatically.
- Defaults are 45 seconds per exchange, 15 seconds for initial cleanup and 1 MiB per reply. Configure `request_timeout`, `close_timeout` and `max_line_bytes` on the client. Requests still have a 64 KiB protocol limit. See [troubleshooting](https://github.com/PrinceEGY/WinHotspot/blob/main/docs/protocol.md#troubleshooting).
