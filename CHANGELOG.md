# Changelog

## Unreleased

- Replace pending releases atomically with `ReschedulePolicy` or `reschedule`. Read current policy details with `LookupClient` or `lookup`.
- Wait for managed changes over the serialized CLI using `wait`. Cooldown expiry now wakes managed waiters.
- Detect Direct ports by WLAN role. Report optional AP readiness, interface identity, scoped addresses, channel and band. Surface explicit radio-unavailable failures and optional Wi-Fi Direct peer addresses.

## 0.1.0

First public release of the Windows library, standalone CLI and optional Python client. Host an offline Wi-Fi Direct network for ordinary Wi-Fi devices and manage connections from your application.

- Resolve a current IPv4 endpoint to a connection session. Old session IDs expire when a device rejoins.
- Close individual connections, schedule releases after a grace period and reactively close retries during a cooldown. Use a policy ID to cancel only the intended restriction.
- Adjust the software admission limit without restarting. Automatic mode leaves capacity to Windows.
- Monitor changes and inspect shutdown diagnostics in .NET. The library targets .NET 8 or later with Windows SDK 19041 or later.
- Integrate through the v1 JSON Lines protocol. Use `describe`, `help schedule` and `session --simulate` offline. Requests are limited to 64 KiB.
- Use the optional Python 3.9+ asyncio client with a separately installed CLI. PowerShell and Node.js examples are included in the source.

### Compatibility and limits

Windows build 19041 or later and a compatible Wi-Fi Direct adapter are required. The self-contained x64 CLI is the primary distribution. The framework-dependent x64 build requires the .NET 10 runtime. The ARM64 build is experimental and has only been cross-published.

Two-phone transfer tests on a pre-release x64 build covered one Intel AC 3165 configuration. Actual adapter capacity, physical slot recovery and other drivers remain unverified. A cooldown allows brief association and cannot enforce access control. Authenticate devices in your application. See [compatibility](docs/compatibility.md).

Users of early prototypes can follow the [migration guide](docs/protocol.md#migrating-from-the-prototype-bridge). WinHotspot does not configure Windows Mobile Hotspot or share internet access.
