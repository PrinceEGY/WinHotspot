"""Hardware-free tests for examples/winhotspot.py (fake children + CLI --simulate)."""
from __future__ import annotations

import asyncio
import json
from pathlib import Path
import sys
import tempfile
import time
import unittest

REPO_ROOT = Path(__file__).resolve().parents[1]
EXAMPLES_DIR = REPO_ROOT / "examples"
if str(EXAMPLES_DIR) not in sys.path:
    sys.path.insert(0, str(EXAMPLES_DIR))

from winhotspot import (  # noqa: E402
    DEFAULT_EXECUTABLE,
    HotspotClosedError,
    HotspotEofError,
    HotspotError,
    HotspotProtocolError,
    HotspotRequestError,
    HotspotResponseTooLargeError,
    HotspotTimeoutError,
    HotspotTransportError,
    WinHotspotClient,
)

FAKE_CHILD_SCRIPT = r"""
import json
import os
import sys
import time

mode = sys.argv[1] if len(sys.argv) > 1 else "normal"
state_file = sys.argv[2] if len(sys.argv) > 2 else ""


def next_launch() -> int:
    if not state_file:
        return 1
    count = 0
    if os.path.exists(state_file):
        with open(state_file, "r", encoding="utf-8") as fh:
            raw = fh.read().strip()
            if raw:
                count = int(raw)
    count += 1
    with open(state_file, "w", encoding="utf-8") as fh:
        fh.write(str(count))
    return count


def emit(obj) -> None:
    sys.stdout.write(json.dumps(obj, separators=(",", ":")) + "\n")
    sys.stdout.flush()


launch = next_launch()
seq = 0

if mode == "stubborn":
    # Reply once, then ignore stdin EOF and sleep until killed.
    line = sys.stdin.readline()
    if line:
        emit({"v": 1, "ok": True, "data": {"state": "running", "pid": os.getpid()}})
    while True:
        time.sleep(1.0)

for raw in sys.stdin:
    req = json.loads(raw)
    op = req.get("op")
    seq += 1

    if mode == "hang_status_first" and launch == 1 and op == "status":
        if state_file:
            with open(state_file + ".entered", "w", encoding="utf-8") as fh:
                fh.write("1")
        time.sleep(30.0)
        sys.exit(0)

    if mode == "eof_first" and launch == 1:
        sys.exit(7)

    if mode == "exit_after_first" and launch == 1 and seq == 1:
        emit({"v": 1, "ok": True, "data": {"launch": launch, "pid": os.getpid()}})
        sys.exit(9)

    if mode == "publisher_failed_after_first" and launch == 1 and seq == 1:
        emit({"v": 1, "ok": True, "data": {"launch": launch, "pid": os.getpid()}})
        emit({
            "v": 1,
            "ok": False,
            "error": {
                "code": "publisher_failed",
                "message": "Simulated publisher stopped.",
                "reason": "radio_unavailable",
                "exit": 5,
            },
        })
        sys.exit(5)

    if mode == "truncated_eof" and launch == 1:
        sys.stdout.write('{"v":1,"ok":true,"data":{"partial":true}')
        sys.stdout.flush()
        sys.exit(4)

    if mode in ("oversized_first", "oversized_stubborn") and launch == 1:
        # Exceed the pipe buffer as well as the configured line limit.
        emit({"v": 1, "ok": True, "data": {"blob": "x" * (4 * 1024 * 1024)}})
        if mode == "oversized_stubborn":
            time.sleep(30)
        continue

    if mode == "large_ok":
        # > 128 KiB single JSON line (well above asyncio's default 64 KiB StreamReader limit).
        devices = [
            {
                "deviceId": f"00000000-0000-0000-0000-{i:012d}",
                "sessionId": None,
                "address": None,
                "graceSeconds": 0,
                "blockSeconds": 30,
                "retryCloses": 0,
            }
            for i in range(1100)
        ]
        emit({"v": 1, "ok": True, "data": {"state": "running", "devices": devices}})
        continue

    if mode == "protocol_case":
        kind = req.get("kind", "")
        if kind == "bad_version":
            emit({"v": 2, "ok": True, "data": {}})
        elif kind == "bool_version":
            emit({"v": True, "ok": True, "data": {}})
        elif kind == "bad_json":
            sys.stdout.write("{not-json\n")
            sys.stdout.flush()
        elif kind == "nonfinite":
            emit({"v": 1, "ok": True, "data": {"nested": [float(req["value"])]}})
        elif kind == "quoted":
            emit({"v": 1, "ok": True, "data": {"value": req["value"], "launch": launch}})
        elif kind == "non_object":
            sys.stdout.write("[]\n")
            sys.stdout.flush()
        elif kind == "missing_ok":
            emit({"v": 1, "data": {}})
        elif kind == "missing_data":
            emit({"v": 1, "ok": True})
        elif kind == "bad_error":
            emit({"v": 1, "ok": False, "error": {"message": "missing code"}})
        elif kind == "error_fields":
            emit({"v": 1, "ok": False, "error": req["fields"]})
        elif kind == "extra_fields":
            emit({"v": 1, "ok": True, "data": {"state": "running"}, "futureField": 123})
        continue

    if mode == "echo_params":
        if op == "wait" and req.get("afterRevision") == 999:
            time.sleep(0.25)
            emit({"v": 1, "ok": True, "data": {"revision": 999, "changed": False}})
            continue
        emit({"v": 1, "ok": True, "data": {"req": req}})
        continue

    if mode == "slow_serial":
        delay = float(req.get("delay", 0.02))
        time.sleep(delay)
        emit({"v": 1, "ok": True, "data": {"seq": seq, "tag": req.get("tag")}})
        continue

    if op == "stop":
        emit({"v": 1, "ok": True, "data": {"state": "closed"}})
        sys.exit(0)

    emit({"v": 1, "ok": True, "data": {"op": op, "launch": launch, "seq": seq, "pid": os.getpid()}})
"""


class FakeChildClientTests(unittest.IsolatedAsyncioTestCase):
    def setUp(self) -> None:
        self._tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self._tmp.cleanup)
        self._dir = Path(self._tmp.name)
        self._script = self._dir / "fake_child.py"
        self._script.write_text(FAKE_CHILD_SCRIPT, encoding="utf-8")

    def _client(
        self,
        mode: str,
        *,
        state_name: str = "",
        request_timeout: float = 5.0,
        close_timeout: float = 0.5,
        max_line_bytes: int = 1024 * 1024,
    ) -> WinHotspotClient:
        args = ["-u", str(self._script), mode]
        if state_name:
            args.append(str(self._dir / state_name))
        client = WinHotspotClient(
            sys.executable,
            request_timeout=request_timeout,
            close_timeout=close_timeout,
            max_line_bytes=max_line_bytes,
        )
        client._args = tuple(args)  # Use a fake subprocess in place of the session executable.
        return client

    async def test_constructor_validation_and_executable_property(self) -> None:
        client = WinHotspotClient(DEFAULT_EXECUTABLE)
        self.assertEqual(client.executable, DEFAULT_EXECUTABLE)
        self.assertTrue(client.simulate)
        with self.assertRaises(ValueError):
            WinHotspotClient(DEFAULT_EXECUTABLE, request_timeout=0)
        with self.assertRaises(ValueError):
            WinHotspotClient(DEFAULT_EXECUTABLE, close_timeout=-1)
        with self.assertRaises(ValueError):
            WinHotspotClient(DEFAULT_EXECUTABLE, max_line_bytes=0)
        with self.assertRaises(ValueError):
            WinHotspotClient(DEFAULT_EXECUTABLE, request_timeout=True)  # type: ignore[arg-type]

    async def test_missing_executable_raises_transport_error(self) -> None:
        missing = self._dir / "does-not-exist.exe"
        client = WinHotspotClient(missing)
        with self.assertRaisesRegex(HotspotTransportError, "executable="):
            await client.open()
        await client.close()

    async def test_large_snapshot_above_64kib_succeeds(self) -> None:
        async with self._client("large_ok") as client:
            data = await client.status()
            self.assertEqual(len(data["devices"]), 1100)
            self.assertGreater(len(json.dumps(data).encode("utf-8")), 64 * 1024)

    async def test_oversized_response_discards_child_and_recovers(self) -> None:
        async with self._client(
            "oversized_first",
            state_name="oversized.txt",
            max_line_bytes=512,
            close_timeout=5.0,
        ) as client:
            first = client._proc
            with self.assertRaises(HotspotResponseTooLargeError):
                await client.status()
            self.assertFalse(client.is_running)
            self.assertEqual(first.returncode, 0)
            self.assertTrue(first.stdout.at_eof())

            recovered = await client.start("Demo", "fixture-only")
            self.assertEqual(recovered["launch"], 2)
            self.assertNotEqual(recovered["pid"], first.pid)

    async def test_oversized_reply_preserves_error_after_forced_exit(self) -> None:
        async with self._client(
            "oversized_stubborn", max_line_bytes=512, close_timeout=0.2
        ) as client:
            first = client._proc
            with self.assertRaises(HotspotResponseTooLargeError):
                await client.status()
            self.assertIsNotNone(first.returncode)
            self.assertTrue(first.stdout.at_eof())
            self.assertFalse(client.is_running)

    async def test_timeout_discards_child_and_recovers(self) -> None:
        async with self._client(
            "hang_status_first",
            state_name="timeout.txt",
            request_timeout=5.0,
            close_timeout=0.2,
        ) as client:
            first = await client.start("Demo", "fixture-only")
            first_pid = first["pid"]
            with self.assertRaises(HotspotTimeoutError):
                await client.status(timeout=0.15)
            self.assertFalse(client.is_running)

            recovered = await client.start("Demo", "fixture-only", timeout=5.0)
            self.assertEqual(recovered["launch"], 2)
            self.assertNotEqual(recovered["pid"], first_pid)

    async def test_eof_mid_request_discards_child_and_recovers(self) -> None:
        async with self._client("eof_first", state_name="eof.txt") as client:
            with self.assertRaises(HotspotEofError) as ctx:
                await client.status()
            self.assertEqual(ctx.exception.returncode, 7)
            self.assertFalse(client.is_running)

            recovered = await client.start("Demo", "fixture-only")
            self.assertEqual(recovered["launch"], 2)

    async def test_eof_between_commands_discards_child_and_recovers(self) -> None:
        async with self._client("exit_after_first", state_name="between.txt") as client:
            first = await client.start("Demo", "fixture-only")
            self.assertEqual(first["launch"], 1)
            deadline = time.monotonic() + 2.0
            while client.is_running and time.monotonic() < deadline:
                await asyncio.sleep(0.01)
            self.assertFalse(client.is_running)
            with self.assertRaises(HotspotEofError) as ctx:
                await client.status()
            self.assertEqual(ctx.exception.returncode, 9)
            self.assertFalse(client.is_running)

            recovered = await client.start("Demo", "fixture-only")
            self.assertEqual(recovered["launch"], 2)

    async def test_terminal_publisher_failed_between_commands_surfaces_error_and_recovers(self) -> None:
        async with self._client("publisher_failed_after_first", state_name="pubfail.txt") as client:
            await client.start("Demo", "fixture-only")
            deadline = time.monotonic() + 2.0
            while client.is_running and time.monotonic() < deadline:
                await asyncio.sleep(0.01)
            self.assertFalse(client.is_running)
            with self.assertRaises(HotspotRequestError) as ctx:
                await client.status()
            self.assertEqual(ctx.exception.code, "publisher_failed")
            self.assertEqual(ctx.exception.exit_code, 5)
            self.assertEqual(ctx.exception.reason, "radio_unavailable")
            self.assertFalse(client.is_running)

            recovered = await client.start("Demo", "fixture-only")
            self.assertEqual(recovered["launch"], 2)

    async def test_truncated_eof_discards_child_and_recovers(self) -> None:
        async with self._client("truncated_eof", state_name="trunc.txt") as client:
            with self.assertRaises(HotspotEofError) as ctx:
                await client.status()
            self.assertEqual(ctx.exception.returncode, 4)
            self.assertFalse(client.is_running)

            recovered = await client.start("Demo", "fixture-only")
            self.assertEqual(recovered["launch"], 2)

    async def test_protocol_violations_discard_child_and_extra_fields_are_ignored(self) -> None:
        bad_kinds = (
            "bad_version",
            "bool_version",
            "bad_json",
            "non_object",
            "missing_ok",
            "missing_data",
            "bad_error",
        )
        async with self._client("protocol_case") as client:
            for kind in bad_kinds:
                with self.subTest(kind=kind):
                    with self.assertRaises(HotspotProtocolError):
                        await client.request("status", kind=kind)
                    self.assertFalse(client.is_running)
            ok = await client.request("status", kind="extra_fields")
            self.assertEqual(ok["state"], "running")

    async def test_nonfinite_json_constants_discard_child_but_quoted_strings_are_valid(self) -> None:
        async with self._client("protocol_case", state_name="constants.txt") as client:
            for launch, value in enumerate(("NaN", "Infinity", "-Infinity"), start=1):
                with self.subTest(value=value):
                    with self.assertRaises(HotspotProtocolError):
                        await client.request("status", kind="nonfinite", value=value)
                    self.assertFalse(client.is_running)
                    reply = await client.request("status", kind="quoted", value=value)
                    self.assertEqual(reply, {"value": value, "launch": launch + 1})

    async def test_concurrent_calls_are_serialized(self) -> None:
        async with self._client("slow_serial") as client:
            results = await asyncio.gather(
                *(client.request("status", tag=f"req-{i}", delay=0.02) for i in range(5))
            )
            self.assertEqual([r["seq"] for r in results], [1, 2, 3, 4, 5])
            self.assertEqual([r["tag"] for r in results], [f"req-{i}" for i in range(5)])

    async def test_malformed_error_fields_discard_child(self) -> None:
        async with self._client("protocol_case") as client:
            for fields in ({"exit": 4}, {"message": "busy"}, {"message": 42, "exit": 4},
                           {"message": "busy", "exit": "4"}, {"message": "", "exit": True}):
                with self.subTest(fields=fields):
                    with self.assertRaises(HotspotProtocolError):
                        await client.request("status", kind="error_fields", fields=dict(code="busy", **fields))
                    self.assertFalse(client.is_running)
            data = await client.request("status", kind="extra_fields")
            self.assertEqual(data["state"], "running")

    async def test_orderly_bounded_cleanup_kills_stubborn_child(self) -> None:
        started = time.monotonic()
        async with self._client("stubborn", close_timeout=0.2) as client:
            data = await client.status()
            self.assertEqual(data["state"], "running")
        elapsed = time.monotonic() - started
        self.assertLess(elapsed, 3.0)
        self.assertTrue(client.closed)
        self.assertFalse(client.is_running)

    async def test_closed_client_rejects_requests(self) -> None:
        client = self._client("normal")
        async with client:
            await client.status()
        with self.assertRaises(HotspotClosedError):
            await client.status()
        with self.assertRaises(HotspotClosedError):
            await client.open()

    async def test_cancellation_mid_request_discards_child(self) -> None:
        entered = self._dir / "cancel.txt.entered"
        async with self._client(
            "hang_status_first",
            state_name="cancel.txt",
            close_timeout=0.2,
        ) as client:
            first = await client.start("Demo", "fixture-only")
            self.assertEqual(first["launch"], 1)
            task = asyncio.create_task(client.status())
            deadline = time.monotonic() + 2.0
            while not entered.exists() and time.monotonic() < deadline:
                await asyncio.sleep(0.01)
            self.assertTrue(entered.exists())
            task.cancel()
            with self.assertRaises(asyncio.CancelledError):
                await task
            self.assertFalse(client.is_running)

            recovered = await client.start("Demo", "fixture-only")
            self.assertEqual(recovered["launch"], 2)

    async def test_serialization_error_never_leaks_passphrase(self) -> None:
        secret = "top-secret-fixture-value-12345"
        async with self._client("normal") as client:
            with self.assertRaises(ValueError) as ctx:
                await client.request("start", ssid="Demo", passphrase=secret, bad=object())
            self.assertNotIn(secret, str(ctx.exception))

    async def test_reschedule_and_wait_request_payloads_and_wait_timeout_padding(self) -> None:
        async with self._client("echo_params", request_timeout=0.1, close_timeout=0.2) as client:
            r1 = await client.reschedule("sid-1", "pol-1", grace_seconds=10)
            self.assertEqual(
                r1["req"],
                {"v": 1, "op": "reschedule", "sessionId": "sid-1", "policyId": "pol-1", "graceSeconds": 10},
            )
            r2 = await client.reschedule("sid-1", "pol-1", grace_seconds=10, block_seconds=30)
            self.assertEqual(
                r2["req"],
                {
                    "v": 1,
                    "op": "reschedule",
                    "sessionId": "sid-1",
                    "policyId": "pol-1",
                    "graceSeconds": 10,
                    "blockSeconds": 30,
                },
            )
            w1 = await client.wait(5, 250)
            self.assertEqual(w1["req"], {"v": 1, "op": "wait", "afterRevision": 5, "timeoutMs": 250})
            # Default transport timeout automatically accommodates valid wait timeout_ms.
            w2 = await client.wait(999, 1000)
            self.assertEqual(w2, {"revision": 999, "changed": False})
            # Explicit timeout= still bounds the exchange.
            with self.assertRaises(HotspotTimeoutError):
                await client.wait(999, 1000, timeout=0.05)


@unittest.skipUnless(DEFAULT_EXECUTABLE.is_file(), "Published CLI required")
class ClientConstructionTests(unittest.TestCase):
    def test_construct_before_asyncio_run_then_contend(self) -> None:
        client = WinHotspotClient(DEFAULT_EXECUTABLE, simulate=True)

        async def run():
            async with client:
                await client.start("Demo", "fixture-only")
                replies = await asyncio.gather(client.status(), client.status())
                self.assertEqual([r["state"] for r in replies], ["running", "running"])

        asyncio.run(run())
        self.assertTrue(client.closed)


@unittest.skipUnless(
    DEFAULT_EXECUTABLE.is_file(),
    f"Published CLI not found at {DEFAULT_EXECUTABLE}",
)
class SimulatedCliIntegrationTests(unittest.IsolatedAsyncioTestCase):
    async def test_rejected_reschedule_keeps_disconnect_and_cooldown(self) -> None:
        async with WinHotspotClient(DEFAULT_EXECUTABLE, simulate=True) as client:
            await client.start("Demo", "fixture-only")
            await client.join("A", "192.0.2.2")
            session = (await client.lookup("192.0.2.2"))["sessionId"]
            scheduled = await client.schedule(session, grace_seconds=10, block_seconds=300)
            policy = scheduled["devices"][0]["policyId"]
            with self.assertRaises(HotspotRequestError) as rejected:
                await client.reschedule(session, policy, grace_seconds=0)
            self.assertEqual(rejected.exception.code, "invalid_argument")
            after = await client.advance(11)
            self.assertEqual(after["clientCount"], 0)
            self.assertEqual(after["devices"][0]["policyId"], policy)
            self.assertEqual(after["devices"][0]["blockSeconds"], 299)
            retry = await client.join("A", "192.0.2.3")
            self.assertEqual(retry["clientCount"], 0)
            self.assertEqual(retry["devices"][0]["retryCloses"], 1)

    async def test_full_simulated_session_and_recoverable_errors(self) -> None:
        secret = "never-leak-this-fixture-secret"
        async with WinHotspotClient(DEFAULT_EXECUTABLE, simulate=True) as client:
            pid = client.pid
            self.assertIsNotNone(pid)

            # Request error before start keeps child alive.
            with self.assertRaises(HotspotRequestError) as ctx:
                await client.status()
            self.assertEqual(ctx.exception.code, "closed")
            self.assertEqual(ctx.exception.exit_code, 4)
            self.assertEqual(client.pid, pid)

            started = await client.start(ssid="OfflineDemo", passphrase=secret, limit=2)
            self.assertEqual(started["state"], "running")
            self.assertEqual(started["limit"], 2)
            self.assertNotIn(secret, json.dumps(started))

            address = "192.0.2.2"
            joined = await client.join("A", address)
            session = await client.lookup(address)
            self.assertEqual(session, joined["devices"][0])
            sid = session["sessionId"]

            scheduled = await client.schedule(sid, grace_seconds=10, block_seconds=60)
            pol1 = scheduled["devices"][0]["policyId"]
            rescheduled = await client.reschedule(sid, pol1, grace_seconds=5, block_seconds=30)
            pol2 = rescheduled["devices"][0]["policyId"]
            self.assertNotEqual(pol1, pol2)
            with self.assertRaises(HotspotRequestError) as stale_pol:
                await client.reschedule(sid, pol1, grace_seconds=2)
            self.assertEqual(stale_pol.exception.code, "stale_policy")

            await client.advance(5)
            await client.join("A", address)

            # Stale session returns typed request error and leaves owner usable.
            with self.assertRaises(HotspotRequestError) as stale:
                await client.disconnect(sid)
            self.assertEqual(stale.exception.code, "stale_session")
            self.assertEqual(stale.exception.exit_code, 4)
            self.assertEqual(client.pid, pid)

            snapshot = await client.status()
            self.assertEqual(snapshot["devices"][0]["retryCloses"], 1)
            self.assertNotIn(secret, json.dumps(snapshot))

            # Bounded wait times out cleanly while unchanged, then reports cooldown expiry.
            blocked_rev = snapshot["revision"]
            self.assertEqual(
                await client.wait(blocked_rev, 20),
                {"revision": blocked_rev, "changed": False},
            )
            expired = await client.advance(30)
            self.assertEqual(expired["devices"], [])
            waited = await client.wait(blocked_rev, 5000)
            self.assertTrue(waited["changed"])
            self.assertEqual(waited["revision"], expired["revision"])

            # Diff active sessionIds to detect new joins across reconnects.
            seen = {d["sessionId"] for d in expired["devices"] if d["sessionId"]}
            rejoined = await client.join("A", address)
            active = {d["sessionId"] for d in rejoined["devices"] if d["sessionId"]}
            self.assertEqual(len(active - seen), 1)

            auto = await client.policy(None)
            self.assertIsNone(auto["limit"])

            closed = await client.stop()
            self.assertEqual(closed["state"], "closed")
            self.assertFalse(client.is_running)

    async def test_concurrent_requests_against_simulated_cli(self) -> None:
        async with WinHotspotClient(DEFAULT_EXECUTABLE, simulate=True) as client:
            await client.start(ssid="OfflineDemo", passphrase="fixture-only", limit=4)
            await client.join("A", "192.0.2.2")
            results = await asyncio.gather(
                client.status(),
                client.lookup("192.0.2.2"),
                client.policy(3),
                client.status(),
            )
            self.assertEqual(results[0]["clientCount"], 1)
            self.assertIn("sessionId", results[1])
            self.assertEqual(results[2]["limit"], 3)
            self.assertEqual(results[3]["limit"], 3)
            await client.stop()

    async def test_large_snapshot_over_64kib_against_simulated_cli(self) -> None:
        async with WinHotspotClient(DEFAULT_EXECUTABLE, simulate=True) as client:
            await client.start(ssid="OfflineDemo", passphrase="fixture-only", limit=1)
            for i in range(500):
                await client.join(str(i), "192.0.2.2")
                sid = (await client.lookup("192.0.2.2"))["sessionId"]
                await client.block(sid, 3600)
            snapshot = await client.status()
            self.assertEqual(snapshot["clientCount"], 0)
            self.assertEqual(len(snapshot["devices"]), 500)
            encoded_len = len(json.dumps(snapshot, separators=(",", ":")).encode("utf-8"))
            self.assertGreater(encoded_len, 64 * 1024)
            await client.stop()

    async def test_context_manager_eof_cleanup_without_explicit_stop(self) -> None:
        client = WinHotspotClient(DEFAULT_EXECUTABLE, simulate=True)
        async with client:
            await client.start(ssid="OfflineDemo", passphrase="fixture-only", limit=1)
            await client.join("A", "192.0.2.2")
        self.assertTrue(client.closed)
        self.assertFalse(client.is_running)


if __name__ == "__main__":
    unittest.main()
