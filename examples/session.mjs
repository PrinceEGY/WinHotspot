// Node.js 20+. This example only opens a simulated session.
import { spawn } from "node:child_process";
import { once } from "node:events";
import { createInterface } from "node:readline";
import { fileURLToPath } from "node:url";

const exe = process.argv[2] ?? fileURLToPath(new URL("../artifacts/win-x64/WinHotspot.Cli.exe", import.meta.url));
const child = spawn(exe, ["session", "--simulate"], { stdio: ["pipe", "pipe", "inherit"], windowsHide: true });
const lines = createInterface({ input: child.stdout, crlfDelay: Infinity })[Symbol.asyncIterator]();
const exited = new Promise(resolve => child.once("close", resolve));
child.stdin.on("error", () => child.stdin.destroy()); // A terminal reply or EOF follows.

async function bounded(work, ms) {
    let timer;
    try {
        return await Promise.race([work, new Promise((_, reject) => {
            timer = setTimeout(() => reject(new Error("Owner timed out")), ms);
        })]);
    } finally {
        clearTimeout(timer);
    }
}

async function exchange(op, fields) {
    const line = JSON.stringify({ ...fields, v: 1, op }) + "\n";
    if (!child.stdin.write(line)) await once(child.stdin, "drain");
    const { done, value } = await lines.next();
    if (done) throw new Error("Owner exited before replying");
    const reply = JSON.parse(value);
    if (reply.v !== 1 || typeof reply.ok !== "boolean") throw new Error("Invalid v1 response");
    if (!reply.ok) throw new Error(reply.error.code);
    return reply.data;
}

// Fail the whole queue on error. Never reuse a pipe after an ambiguous exchange.
let tail = once(child, "spawn");
function call(op, fields = {}) {
    tail = tail.then(() => bounded(exchange(op, fields), 45000));
    return tail;
}

try {
    await call("start", { ssid: "OfflineDemo", passphrase: "fixture-only", limit: 2 });
    const address = "192.0.2.2";
    await call("join", { device: "A", address });
    const { sessionId } = await call("lookup", { address });
    await call("schedule", { sessionId, graceSeconds: 5, blockSeconds: 30 });
    console.log(await call("advance", { seconds: 5 }));
    await call("stop");
} finally {
    child.stdin.end();
    try {
        if (await bounded(exited, 15000) !== 0) process.exitCode = 1;
    } catch {
        child.kill("SIGKILL");
        await bounded(exited, 5000);
        process.exitCode = 1;
    }
}
