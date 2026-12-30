"""Python 3.9+. Simulates by default. Pass --live to start a real offline AP."""
from __future__ import annotations

import argparse
import asyncio
from getpass import getpass
from pathlib import Path
from typing import Optional, Sequence

try:
    from winhotspot import DEFAULT_EXECUTABLE, WinHotspotClient
except ImportError:
    from .winhotspot import DEFAULT_EXECUTABLE, WinHotspotClient


async def demo(exe: Path = DEFAULT_EXECUTABLE, live: bool = False) -> None:
    secret = getpass("AP passphrase: ") if live else "fixture-only"
    async with WinHotspotClient(exe, simulate=not live) as client:
        await client.start(ssid="OfflineDemo", passphrase=secret, limit=2)
        if live:
            await asyncio.to_thread(
                input,
                "Connect a phone, then press Enter to count clients and stop. ",
            )
        else:
            address = "192.0.2.2"
            await client.join("A", address)
            session = await client.lookup(address)
            await client.schedule(session["sessionId"], grace_seconds=5, block_seconds=30)
            await client.advance(5)
            await client.join("A", address)
        snapshot = await client.status()
        print({"clientCount": snapshot["clientCount"]} if live else snapshot)
        await client.stop()


def main(argv: Optional[Sequence[str]] = None) -> None:
    parser = argparse.ArgumentParser(
        description="WinHotspot session demo (simulates by default)."
    )
    parser.add_argument(
        "--live",
        action="store_true",
        help="Start a real offline Wi-Fi Direct AP instead of simulating.",
    )
    parser.add_argument(
        "--exe",
        type=Path,
        default=DEFAULT_EXECUTABLE,
        help="Path to WinHotspot.Cli.exe.",
    )
    args = parser.parse_args(argv)
    asyncio.run(demo(args.exe, live=args.live))


if __name__ == "__main__":
    main()
