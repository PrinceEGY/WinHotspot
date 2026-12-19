"""Offline acceptance checks against the actual published single file."""
import json
from pathlib import Path
import subprocess

exe = Path(__file__).resolve().parents[1] / "artifacts/win-x64/WinHotspot.Cli.exe"
secret = "never-print-this-fixture"


def run(*args, code=0, stdin=""):
    r = subprocess.run([exe, *args], input=stdin, encoding="utf-8", capture_output=True, timeout=20)
    assert r.returncode == code and not r.stderr and secret not in r.stdout, args
    return r.stdout


help_text = run("help")
assert "session" in help_text and "--upstream" not in help_text
contract = json.loads(run("describe"))["data"]
assert set(contract["commands"]) == {"help", "describe", "capabilities", "session"}
assert contract["capabilities"]["blocking"] == "reactive"
assert not contract["capabilities"]["internetSharing"]
assert set(contract["session"]["fields"]) == {
    "start", "status", "lookup", "disconnect", "block", "unblock", "schedule", "cancel",
    "policy", "stop", "join", "leave", "advance"
}
for args in [["invalid"], ["session", "--adapter", "bad"], ["help", "--simulate"],
             ["session", "--simulate", "--simulate"], ["help", "--json"]]:
    r = json.loads(run(*args, "--json", code=2))
    assert r["v"] == 1 and r["error"]["code"] == "invalid_argument"

# No real session start here, even as a negative test.
r = run("session", stdin='{"v":1,"op":"join","device":"a","address":"192.0.2.2"}\n')
assert json.loads(r)["error"]["exit"] == 2
for limit in (1, 2, None):
    with subprocess.Popen([exe, "session", "--simulate"], stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                          stderr=subprocess.PIPE, text=True, encoding="utf-8") as proc:
        def send(line, error=None):
            print(line, file=proc.stdin, flush=True)
            raw = proc.stdout.readline()
            assert secret not in raw and raw
            reply = json.loads(raw)
            assert reply["v"] == 1
            if error:
                assert not reply["ok"] and reply["error"]["code"] == error
            else:
                assert reply["ok"], reply
                return reply["data"]

        def call(op, error=None, **params):
            return send(json.dumps(dict(v=1, op=op, **params)), error)

        try:
            send("{" + secret, "invalid_json")
            send("null", "invalid_json")
            send('{"v":1,"op":"start","ssid":"x","passphrase":"fixture-only","limit?":1}', "invalid_argument")
            send('{"v":2,"op":"start"}', "invalid_version")
            send('{"v":1,"op":"stop","op":"start"}', "invalid_json")
            call("status", "closed")
            call("start", "invalid_argument", ssid="x", passphrase=secret, limit=0)
            call("start", ssid="مكتب", passphrase=secret, limit=limit)
            call("status", "invalid_argument", extra=secret)
            address = "192.0.2.2"
            a = call("join", device="a", address=address)["devices"][0]
            sid = call("lookup", address=address)["sessionId"]
            assert sid == a["sessionId"]
            state = call("join", device="b", address="192.0.2.3")
            assert state["clientCount"] == (1 if limit == 1 else 2)
            call("schedule", sessionId=sid, graceSeconds=2, blockSeconds=5)
            call("leave", device="a")
            call("join", device="c", address=address)
            new = call("lookup", address=address)["sessionId"]
            assert new != sid
            call("disconnect", "stale_session", sessionId=sid)
            call("advance", seconds=2)
            state = call("join", device="a", address=address)
            assert state["devices"][0]["retryCloses"] == 1
            assert call("lookup", address=address)["sessionId"] == new
            call("disconnect", sessionId=new)
            call("advance", seconds=5)
            call("join", device="a", address=address)
            again = call("lookup", address=address)["sessionId"]
            assert again != sid
            call("block", sessionId=again, seconds=10)
            call("unblock", deviceId=a["deviceId"])
            d = call("join", device="a", address=address)["devices"][0]
            call("schedule", sessionId=d["sessionId"], graceSeconds=1, blockSeconds=2)
            assert all(item["deviceId"] != d["deviceId"] for item in call("advance", seconds=10)["devices"])
            assert call("policy", limit=None)["limit"] is None
            if limit is not None:
                assert call("stop")["state"] == "closed"
        finally:
            proc.stdin.close()
            assert proc.wait(timeout=10) == 0
            assert not proc.stderr.read() and not proc.stdout.read()
print("CLI smoke passed (auto, 1, 2, EOF, errors, secret redaction).")
