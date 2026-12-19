# WinHotspot integration

- Windows .NET applications can reference src/WinHotspot. Other hosts can spawn the published WinHotspot.Cli.exe. Keep both APIs in sync. Read docs/protocol.md for request fields, response envelopes, errors and bridge migration.
- Use `describe` for offline discovery. `capabilities` reads API presence and conflicts on the real machine. `start`, `status` and `stop` are operations inside `session`. Never run live radio operations as automated tests. Use `session --simulate` with JSON lines or fake ILink instances.
- Keep the managed owner alive, serialize requests, flush each line, match one response and handle EOF. Recreate the child after a timeout. Never log passphrases or put them in command arguments.
- Capture sessionId at lookup time. Never use a historical IP for a delayed mutation. DeviceId is local to a single publisher. Hardware capacity and actual disassociation cannot be inferred from handle counts.
- Run `./verify.ps1` on Windows with the .NET 10 SDK, PowerShell 7.3+ and Python 3.9+. It builds local artifacts only. See docs/validation.md for opt-in hardware checks.
