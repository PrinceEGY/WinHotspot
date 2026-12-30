"""Offline acceptance checks against the actual published single file."""
import json
from pathlib import Path
import subprocess
import sys
import threading

exe = Path(sys.argv[1]) if len(sys.argv) == 2 else Path(__file__).resolve().parents[1] / "artifacts/win-x64/WinHotspot.Cli.exe"
secret = "never-print-this-fixture"
secret_bytes = secret.encode("utf-8")
MAX_REQUEST_BYTES = 64 * 1024
MAX_REPLY_BYTES = 64 * 1024


def read_bounded(stream, *, limit=MAX_REPLY_BYTES, line=True, timeout=10.0):
    result = []
    error = []

    def target():
        try:
            data = stream.readline(limit + 1) if line else stream.read(limit + 1)
            result.append(data)
        except BaseException as exc:
            error.append(exc)

    thread = threading.Thread(target=target, daemon=True)
    thread.start()
    thread.join(timeout)
    if thread.is_alive():
        raise TimeoutError(f"Timed out reading child output after {timeout}s")
    if error:
        raise error[0]
    data = result[0]
    assert len(data) <= limit, f"Child output exceeded {limit} bytes"
    if line and data:
        assert data.endswith(b"\n"), f"Expected newline-terminated reply: {data[:120]!r}"
    return data


def run(*args, code=0, stdin=b""):
    payload = stdin.encode("utf-8") if isinstance(stdin, str) else stdin
    r = subprocess.run([exe, *args], input=payload, capture_output=True, timeout=20)
    assert len(r.stdout) <= MAX_REPLY_BYTES and len(r.stderr) <= MAX_REPLY_BYTES, args
    assert r.returncode == code and not r.stderr and secret_bytes not in r.stdout, (args, r.returncode, r.stderr)
    return r.stdout.decode("utf-8", errors="strict")


class SimSession:
    def __init__(self, args=("session", "--simulate")):
        self.args = args
        self.proc = None

    def __enter__(self):
        self.proc = subprocess.Popen(
            [exe, *self.args],
            stdin=subprocess.PIPE,
            stdout=subprocess.PIPE,
            stderr=subprocess.PIPE,
        )
        return self

    def send_bytes(self, raw_line: bytes, error=None, exit_code=None):
        self.proc.stdin.write(raw_line)
        self.proc.stdin.flush()
        raw = read_bounded(self.proc.stdout, limit=MAX_REPLY_BYTES, line=True, timeout=10.0)
        assert raw and secret_bytes not in raw
        text = raw.decode("utf-8", errors="strict")
        reply = json.loads(text)
        assert reply["v"] == 1
        if error:
            assert not reply["ok"] and reply["error"]["code"] == error, reply
            if exit_code is not None:
                assert reply["error"]["exit"] == exit_code, reply
            return reply["error"]
        assert reply["ok"], reply
        return reply["data"]

    def send(self, line: str, error=None, exit_code=None, newline="\n"):
        return self.send_bytes((line + newline).encode("utf-8"), error=error, exit_code=exit_code)

    def call(self, op, error=None, exit_code=None, **params):
        return self.send(json.dumps(dict(v=1, op=op, **params)), error=error, exit_code=exit_code)

    def __exit__(self, exc_type, exc, tb):
        try:
            if self.proc.stdin and not self.proc.stdin.closed:
                self.proc.stdin.close()
            if exc_type is not None:
                self.proc.kill()
                self.proc.wait(timeout=5)
                return False
            assert self.proc.wait(timeout=10) == 0
            assert not read_bounded(self.proc.stderr, limit=4096, line=False, timeout=5.0)
            assert not read_bounded(self.proc.stdout, limit=4096, line=False, timeout=5.0)
        finally:
            if self.proc.poll() is None:
                self.proc.kill()
                self.proc.wait(timeout=5)
            for stream in (self.proc.stdin, self.proc.stdout, self.proc.stderr):
                if stream and not stream.closed:
                    stream.close()


# 1. Offline discovery: help & describe
help_text = run("help")
assert "session" in help_text and "--upstream" not in help_text
contract = json.loads(run("describe"))["data"]
assert contract == json.loads(run("help", "--json"))["data"]
assert contract["protocolVersion"] == 1
assert isinstance(contract["implementationVersion"], str) and contract["implementationVersion"].strip()
assert set(contract["commands"]) == {"help", "describe", "capabilities", "session"}
assert contract["capabilities"]["blocking"] == "reactive"
assert not contract["capabilities"]["internetSharing"]
assert contract["capabilities"]["physicalCapacity"] == "unknown"
assert contract["schemas"]["responses"]["capabilities"]["reportedMaxMobileApClients"] == "integer|null"
assert contract["capabilities"]["bandSelectionSupported"] is False
responses = contract["schemas"]["responses"]
assert responses["capabilities"]["bandSelectionSupported"] == "boolean"
assert responses["snapshot"]["apInterface"] == "apInterface|null"
assert set(responses["apInterface"]) == {"state", "id", "ipv4Index", "ipv6Index", "linkLocalAddress", "channel", "band"}
assert responses["device"]["macAddress"] == "mac|null"
assert contract["session"]["maxRequestBytes"] == MAX_REQUEST_BYTES
assert set(contract["session"]["fields"]) == {
    "start", "status", "lookup", "wait", "disconnect", "block", "unblock", "schedule", "reschedule",
    "cancel", "policy", "stop", "join", "leave", "advance"
}
expected_errors = {
    "invalid_argument": 2, "invalid_json": 2, "invalid_version": 2,
    "unsupported": 3, "access_denied": 3,
    "busy": 4, "closed": 4, "no_unique_client": 4, "stale_session": 4,
    "stale_policy": 4, "unknown_device": 4, "scheduled": 4,
    "publisher_failed": 5, "operation_failed": 5, "timeout": 5,
    "cancelled": 130,
}
assert set(contract["errors"]) == set(expected_errors)
for code_name, exit_code in expected_errors.items():
    assert contract["errors"][code_name]["exit"] == exit_code
    assert contract["errors"][code_name]["description"]
assert set(contract["schemas"]["operations"]) == set(contract["session"]["fields"])
assert set(contract["schemas"]["envelope"]) == {"request", "success", "error"}
assert set(contract["schemas"]["responses"]) == {"capabilities", "snapshot", "device", "lookup", "wait", "stop", "apInterface"}
assert contract["constraints"]["maxRequestBytes"] == MAX_REQUEST_BYTES
assert contract["constraints"]["afterRevision"] == {"min": 0}
assert contract["constraints"]["waitTimeoutMs"] == {"min": 1, "max": 30000}
assert contract["constraints"]["address"]["rejectOctal"] is True
assert contract["constraints"]["passphrase"]["secret"] is True
assert "simulation only" in run("help", "join").lower()
assert "blockSeconds" in run("help", "schedule")
assert "policyId" in run("help", "reschedule")
assert "timeoutMs" in run("help", "wait")
assert "session stdin" in json.loads(run("status", "--json", code=2))["error"]["message"]
assert json.loads(run("help", "schedule", "--json"))["data"] == contract["schemas"]["operations"]["schedule"]
assert json.loads(run("help", "reschedule", "--json"))["data"] == contract["schemas"]["operations"]["reschedule"]
assert json.loads(run("help", "wait", "--json"))["data"] == contract["schemas"]["operations"]["wait"]
assert json.loads(run("help", secret, "--json", code=2))["error"]["code"] == "invalid_argument"
for op, schema in contract["schemas"]["operations"].items():
    assert schema["summary"] and op in contract["session"]["fields"]
    assert schema["response"] in contract["schemas"]["responses"]
example = contract["session"]["simulationExample"]
assert example == [json.loads(line) for line in help_text.splitlines() if line.startswith("{")]
with SimSession() as demo:
    assert "passphrase" in demo.call("start", "invalid_argument", ssid="demo")["message"]
    assert "limit" in demo.call("start", "invalid_argument", ssid="demo", passphrase=secret, limit=0)["message"]
    demo.call(secret, "invalid_argument")
    demo.call("status", "invalid_argument", **{secret: secret})
    started, joined, found, stopped = [demo.send(json.dumps(step)) for step in example]
    assert started["apInterface"] is None and joined["apInterface"] is None
    assert joined["devices"][0]["macAddress"] is None
    assert set(found) == set(contract["schemas"]["responses"]["lookup"])
    assert found == joined["devices"][0]
    assert started["state"] == "running" and stopped["state"] == "closed"
with SimSession() as demo:
    demo.call("start", ssid="demo", passphrase=secret)
    assert "sessionId" in demo.call("disconnect", "invalid_argument", sessionId=secret)["message"]
    demo.call("stop")

for args in [["invalid"], ["session", "--adapter", "bad"], ["help", "--simulate"],
             ["session", "--simulate", "--simulate"], ["help", "--json"]]:
    r = json.loads(run(*args, "--json", code=2))
    assert r["v"] == 1 and r["error"]["code"] == "invalid_argument"

# 2. No real session start here, even as a negative test.
r = run("session", stdin='{"v":1,"op":"join","device":"a","address":"192.0.2.2"}\n')
assert json.loads(r)["error"]["exit"] == 2

# 3. Framing: optional initial BOM, BOM-only EOF, truncated BOM, final line without LF
assert run("session", "--simulate", stdin=b"\xef\xbb\xbf") == ""
r_partial_bom = json.loads(run("session", "--simulate", stdin=b"\xef\xbb"))
assert not r_partial_bom["ok"] and r_partial_bom["error"]["code"] == "invalid_json"
r_no_lf = json.loads(run("session", "--simulate", stdin=b'{"v":1,"op":"stop"}'))
assert r_no_lf["ok"] and r_no_lf["data"]["state"] == "closed"
r_oversized_eof = json.loads(run("session", "--simulate", stdin=b"a" * (MAX_REQUEST_BYTES + 1)))
assert not r_oversized_eof["ok"] and r_oversized_eof["error"]["code"] == "invalid_argument"

with SimSession() as sim:
    # Optional initial BOM on first request + CRLF + valid surrogate pair emoji SSID
    sim.send_bytes(
        b'\xef\xbb\xbf{"v":1,"op":"start","ssid":"\\uD83D\\uDE00","passphrase":"' + secret_bytes + b'"}\r\n'
    )
    # BOM on a subsequent line is not stripped
    sim.send_bytes(b'\xef\xbb\xbf{"v":1,"op":"status"}\n', error="invalid_json", exit_code=2)
    # Empty line and CRLF empty line
    sim.send_bytes(b"\n", error="invalid_json", exit_code=2)
    sim.send_bytes(b"\r\n", error="invalid_json", exit_code=2)
    # Strict UTF-8 rejects invalid byte sequences, overlong encodings and UTF-8 surrogates
    for bad_utf8 in (
        b'{"v":1,"op":"status","x":"\xff' + secret_bytes + b'"}\n',
        b'{"v":1,"op":"status","x":"\xc0\xaf"}\n',
        b'{"v":1,"op":"status","x":"\xed\xa0\x80"}\n',
    ):
        sim.send_bytes(bad_utf8, error="invalid_json", exit_code=2)
    # Unpaired UTF-16 surrogates in values, op and property keys fail as invalid_json (exit 2)
    for bad_surrogate in (
        '{"v":1,"op":"start","ssid":"\\uD800","passphrase":"' + secret + '"}',
        '{"v":1,"op":"start","ssid":"\\uDC00","passphrase":"' + secret + '"}',
        '{"v":1,"op":"start","ssid":"\\uD800x","passphrase":"' + secret + '"}',
        '{"v":1,"op":"start","ssid":"\\uDC00\\uD800","passphrase":"' + secret + '"}',
        '{"v":1,"op":"\\uD800"}',
        '{"v":1,"op":"status","\\uD800":1}',
        '{"v":1,"op":"status","x":["\\uDC00"]}',
    ):
        sim.send(bad_surrogate, error="invalid_json", exit_code=2)
    # Exact 64 KiB boundary (with LF and with CRLF) succeeds
    base = b'{"v":1,"op":"status"}'
    exact = base + b" " * (MAX_REQUEST_BYTES - len(base))
    assert len(exact) == MAX_REQUEST_BYTES
    assert sim.send_bytes(exact + b"\n")["state"] == "running"
    assert sim.send_bytes(exact + b"\r\n")["state"] == "running"
    # 1 byte over 64 KiB (LF and CRLF) fails and recovers
    over1 = base + b" " * (MAX_REQUEST_BYTES - len(base) + 1)
    assert len(over1) == MAX_REQUEST_BYTES + 1
    sim.send_bytes(over1 + b"\n", error="invalid_argument", exit_code=2)
    assert sim.call("status")["state"] == "running"
    sim.send_bytes(over1 + b"\r\n", error="invalid_argument", exit_code=2)
    assert sim.call("status")["state"] == "running"
    # Multi-chunk oversized line containing secret fails without leaking secret and recovers cleanly
    huge = b'{"v":1,"op":"start","ssid":"x","passphrase":"' + secret_bytes + b'","pad":"' + (b"A" * 200_000) + b'"}\n'
    sim.send_bytes(huge, error="invalid_argument", exit_code=2)
    assert sim.call("status")["state"] == "running"
    assert sim.call("stop")["state"] == "closed"

# 4. Simulated policy lifecycle, canonical IPv4 and departed fake cleanup
for limit in (1, 2, None):
    with SimSession() as sim:
        sim.send("{" + secret, "invalid_json", 2)
        sim.send("null", "invalid_json", 2)
        sim.send('{"v":1,"op":"start","ssid":"x","passphrase":"fixture-only","limit?":1}', "invalid_argument", 2)
        sim.send('{"v":2,"op":"start"}', "invalid_version", 2)
        sim.send('{"v":1,"op":"stop","op":"start"}', "invalid_json", 2)
        sim.call("status", "closed", 4)
        sim.call("start", "invalid_argument", 2, ssid="x", passphrase=secret, limit=0)
        started = sim.call("start", ssid="مكتب", passphrase=secret, limit=limit)
        assert set(started) == set(contract["schemas"]["responses"]["snapshot"])
        sim.call("status", "invalid_argument", 2, extra=secret)

        # Canonical IPv4 validation: reject octal, leading zeros, shorthand, hex, IPv6, malformed
        for bad_ip in (
            "010.0.0.1", "192.0.2.010", "192.0.2.00", "192.0.2.08",
            "192.0.2", "3221225986", "0x7f.0.0.1", "::1",
            " 192.0.2.2", "192.0.2.2 ", "192.0.2.256", "192.0.2.2.", "",
        ):
            sim.call("join", "invalid_argument", 2, device="bad", address=bad_ip)
            sim.call("lookup", "invalid_argument", 2, address=bad_ip)

        address = "192.0.2.8"
        a = sim.call("join", device="a", address=address)["devices"][0]
        assert set(contract["schemas"]["responses"]["device"]) == set(a)
        # Octal equivalent of 192.0.2.8 must not match via lookup
        sim.call("lookup", "invalid_argument", 2, address="192.0.2.010")
        found_a = sim.call("lookup", address=address)
        assert set(found_a) == set(contract["schemas"]["responses"]["lookup"])
        assert found_a == a
        sid = found_a["sessionId"]
        assert sim.call("lookup", address="::ffff:" + address) == found_a
        state = sim.call("join", device="b", address="192.0.2.3")
        assert state["clientCount"] == (1 if limit == 1 else 2)
        if limit == 1:
            # Denied join must not leave a stale fake behind
            sim.call("leave", "invalid_argument", 2, device="b")
        old = sim.call("schedule", sessionId=sid, graceSeconds=1)["devices"][0]["policyId"]
        sim.call("schedule", "scheduled", 4, sessionId=sid, graceSeconds=1)
        # Invalid or stale reschedule must leave the active schedule untouched.
        sim.call("reschedule", "invalid_argument", 2, sessionId=sid, policyId=old, graceSeconds=0)
        sim.call("reschedule", "stale_policy", 4, sessionId=sid, policyId=a["deviceId"], graceSeconds=5)
        sim.call("reschedule", "stale_session", 4, sessionId=a["deviceId"], policyId=old, graceSeconds=5)
        assert sim.call("lookup", address=address)["policyId"] == old
        rescheduled = sim.call("reschedule", sessionId=sid, policyId=old, graceSeconds=3, blockSeconds=4)
        rotated = rescheduled["devices"][0]["policyId"]
        assert rotated and rotated != old
        assert rescheduled["devices"][0]["graceSeconds"] == 3
        sim.call("reschedule", "stale_policy", 4, sessionId=sid, policyId=old, graceSeconds=2)
        sim.call("schedule", "scheduled", 4, sessionId=sid, graceSeconds=1)
        sim.call("cancel", deviceId=a["deviceId"], policyId=rotated)
        scheduled = sim.call("schedule", sessionId=sid, graceSeconds=2, blockSeconds=5)
        current = scheduled["devices"][0]["policyId"]
        assert current and current != old and current != rotated
        sim.call("cancel", "stale_policy", 4, deviceId=a["deviceId"], policyId=rotated)
        sim.call("leave", device="a")
        # Departed fake must be cleaned up so a second leave fails
        sim.call("leave", "invalid_argument", 2, device="a")
        sim.call("join", device="c", address=address)
        new = sim.call("lookup", address=address)["sessionId"]
        assert new != sid
        sim.call("disconnect", "stale_session", 4, sessionId=sid)
        sim.call("advance", seconds=2)
        state = sim.call("join", device="a", address=address)
        assert state["devices"][0]["retryCloses"] == 1
        assert state["devices"][0]["policyId"] == current
        # Blocked retry must not leave a stale fake behind
        sim.call("leave", "invalid_argument", 2, device="a")
        assert sim.call("lookup", address=address)["sessionId"] == new
        sim.call("disconnect", sessionId=new)
        # Disconnected fake must be cleaned up
        sim.call("leave", "invalid_argument", 2, device="c")
        sim.call("advance", seconds=5)
        sim.call("join", device="a", address=address)
        again = sim.call("lookup", address=address)["sessionId"]
        assert again != sid
        blocked_state = sim.call("block", sessionId=again, seconds=10)
        # Blocked fake must be cleaned up
        sim.call("leave", "invalid_argument", 2, device="a")
        # Bounded wait validation, timeout and cooldown-expiry revision wake.
        sim.call("wait", "invalid_argument", 2, afterRevision=-1, timeoutMs=10)
        sim.call("wait", "invalid_argument", 2, afterRevision=0, timeoutMs=0)
        sim.call("wait", "invalid_argument", 2, afterRevision=0, timeoutMs=30001)
        blocked_rev = blocked_state["revision"]
        waited_timeout = sim.call("wait", afterRevision=blocked_rev, timeoutMs=20)
        assert set(waited_timeout) == set(contract["schemas"]["responses"]["wait"])
        assert waited_timeout == {"revision": blocked_rev, "changed": False}
        mid_block = sim.call("advance", seconds=5)
        assert mid_block["revision"] == blocked_rev
        after_block = sim.call("advance", seconds=5)
        assert after_block["revision"] > blocked_rev
        assert all(item["deviceId"] != a["deviceId"] for item in after_block["devices"])
        waited_changed = sim.call("wait", afterRevision=blocked_rev, timeoutMs=5000)
        assert waited_changed == {"revision": after_block["revision"], "changed": True}
        d0 = sim.call("join", device="a", address=address)["devices"][0]
        sim.call("block", sessionId=d0["sessionId"], seconds=10)
        sim.call("unblock", deviceId=a["deviceId"])
        d = sim.call("join", device="a", address=address)["devices"][0]
        seen_sessions = {d["sessionId"]}
        sim.call("leave", device="a")
        rejoined_snap = sim.call("join", device="a", address=address)
        active_sessions = {item["sessionId"] for item in rejoined_snap["devices"] if item["sessionId"]}
        assert active_sessions - seen_sessions
        d = rejoined_snap["devices"][0]
        sim.call("schedule", sessionId=d["sessionId"], graceSeconds=1, blockSeconds=2)
        assert all(item["deviceId"] != d["deviceId"] for item in sim.call("advance", seconds=10)["devices"])
        # Schedule-expired fake must be cleaned up
        sim.call("leave", "invalid_argument", 2, device="a")
        assert sim.call("policy", limit=None)["limit"] is None
        # Boundary canonical IPv4 addresses still work
        sim.call("join", device="z", address="0.0.0.0")
        assert sim.call("lookup", address="0.0.0.0")["sessionId"]
        sim.call("leave", device="z")
        if limit is not None:
            assert sim.call("stop") == {"state": "closed", "closeErrors": 0, "connectionErrors": 0}

print("CLI smoke passed (describe, framing, surrogates, 64KiB recovery, IPv4, cleanup, limits, EOF, redaction).")
