"""Python 3.9+. Simulates by default. Pass --live to start a real offline AP."""
import asyncio
from getpass import getpass
import json
from pathlib import Path
import sys


async def demo(exe: Path, live: bool = False) -> None:
    secret = getpass("AP passphrase: ") if live else "fixture-only"
    args = ["session"] if live else ["session", "--simulate"]
    proc = await asyncio.create_subprocess_exec(
        str(exe), *args, stdin=asyncio.subprocess.PIPE, stdout=asyncio.subprocess.PIPE
    )

    async def call(op, **params):
        # One outstanding request. After a timeout, discard this process and pipe.
        line = json.dumps(dict(v=1, op=op, **params)) + "\n"
        proc.stdin.write(line.encode("utf-8"))
        await proc.stdin.drain()
        raw = await asyncio.wait_for(proc.stdout.readline(), timeout=45)
        if not raw:
            raise RuntimeError("Hotspot owner exited before replying")
        reply = json.loads(raw)
        if reply["v"] != 1 or not reply["ok"]:
            raise RuntimeError(reply.get("error", "Unsupported protocol version"))
        return reply["data"]

    try:
        await call("start", ssid="OfflineDemo", passphrase=secret, limit=2)
        if live:
            await asyncio.to_thread(input, "Connect a phone, then press Enter to list clients and stop. ")
        else:
            address = "192.0.2.2"
            await call("join", device="A", address=address)
            session = await call("lookup", address=address)
            await call("schedule", sessionId=session["sessionId"], graceSeconds=5, blockSeconds=30)
            await call("advance", seconds=5)
            await call("join", device="A", address=address)
        print(await call("status"))
        await call("stop")
    finally:
        proc.stdin.close()  # EOF also requests cleanup on errors.
        try:
            await asyncio.wait_for(proc.wait(), timeout=15)
        except asyncio.TimeoutError:
            proc.kill()
            await proc.wait()
            raise


if __name__ == "__main__":
    cli = Path(__file__).resolve().parents[1] / "artifacts/win-x64/WinHotspot.Cli.exe"
    asyncio.run(demo(cli, live=sys.argv[1:] == ["--live"]))
