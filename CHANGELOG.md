# Changelog

## 0.1.0-preview.5 (unreleased)

- Report the optional Windows P2P Mobile AP client maximum in C# discovery and CLI capabilities. Admission and startup are unchanged.
- Isolate endpoint reads and reject ambiguous lookup, incomplete DHCP and noncanonical IPv4. IPv4-mapped addresses are accepted.
- Reconcile delayed departures, bound retry work, fence queued requests across deadlines and preserve device IDs across idle eviction.
- Add conditional policy cancellation, managed change notifications and shutdown diagnostics. Existing v1 operations and C# methods remain available.
- Drain detached closes before releasing ownership. Use a one-shot scheduler for release deadlines.
- Limit strict UTF-8 requests to 64 KiB and expand offline discovery. Simulation rejects repeated departures of inactive links.
- Lower the library SDK target to Windows 19041. Verify .NET 8 and .NET 10 consumers.
- Add an asyncio client, Node.js simulation, bounded PowerShell cleanup and Windows artifact staging.

Two-phone transfer testing covered one Intel AC 3165 configuration. See [compatibility](docs/compatibility.md).

## 0.1.0-preview.4

Focused the library and CLI on offline Wi-Fi Direct. Removed Mobile Hotspot management and retained read-only conflict checks. See [protocol migration](docs/protocol.md).
