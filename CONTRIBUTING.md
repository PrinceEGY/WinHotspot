# Contributing to WinHotspot

## Local checks

Use Windows, the .NET 10 SDK, PowerShell 7.3+ and Python 3.9+. Run `./verify.ps1` from the repository root. To choose a Python interpreter, pass `-Python 'path/to/python.exe'`. Use `dotnet test -c Release` for the fast .NET checks.

The full script builds with warnings as errors, runs the tests, packs the library, publishes the self-contained x64 CLI, checks an independent package consumer, exercises the CLI and runs the examples. The consumer builds against both .NET 8 and .NET 10 and can roll forward to a newer runtime. Install Node.js 20+ to run the Node example in local verification. CI includes Node. Verification copies the project and its source to a fresh temporary directory outside the checkout. It uses a clean package cache, checks the restored package hash and verifies IntelliSense entries in the installed XML. The sample stays outside the solution because it needs the package built first.

Keep automated tests hardware-free. Use fake links or `session --simulate`. Live commands, including discovery and status queries, belong in the [manual checklist](docs/validation.md). Keep credentials and identifying network data out of issues, logs and fixtures.

## Code map

| Location | Responsibility |
|---|---|
| [Managed](src/WinHotspot/Managed) | Publisher lifetime, Wi-Fi Direct handle adapter, client sessions and timed policy |
| [Library root](src/WinHotspot) | Shared validation, ownership lease, exception type and NuGet metadata |
| [CLI](src/WinHotspot.Cli) | Command dispatch, help and discovery, JSON framing, error mapping and simulation |
| [Tests](tests) | .NET lifecycle and controller tests, plus Python checks against the published EXE |
| [Examples](examples) | A standalone C# package consumer and Python and PowerShell subprocess clients |

The Python distribution uses [pyproject.toml](pyproject.toml) to package only the [asyncio client](examples/winhotspot.py). Its development version is independent from the CLI version. Keep the copyable module dependency-free. After packaging changes, run the [clean environment example](docs/python.md#first-run-without-wi-fi) to exercise the installed client.

Keep radio and policy decisions in the library. The CLI calls the same API as other clients. Its simulator uses the internal `ILink` boundary and a manual clock so tests run the real controller. Keep those testing hooks out of the public API.

### Ownership and concurrency

- WinHotspot only reads Windows tethering state to check for conflicts. A managed owner holds the cross-process lease for the entire publisher lifetime. External applications can still change Windows state.
- `ManagedHotspot` owns lifetime and shutdown. `WindowsPublisherBackend` adapts WinRT events and requests. Tests substitute an internal fake. `DirectLink` wraps a WinRT handle. `PeerController` serializes same-device acquisition, protects shared state and closes detached handles outside the lock.
- Every connection gets a fresh session ID. Device IDs survive reconnection within a run. Capture the policy ID for delayed cancellations. Look up addresses at the time of the event and keep the session ID. A timer attached to a device survives early departure. A stale callback must never close a replacement handle.
- For policy changes, cover clock jumps, retries, duplicate callbacks, address reuse and teardown. A fake handle test cannot establish actual Wi-Fi disassociation.

### API and distribution

Keep C# XML summaries, the CLI command catalog, the [v1 protocol](docs/protocol.md) and examples aligned. Preserve existing wire names, field types and error codes for v1. Test old callers before introducing incompatible changes.

The [embedded catalog](src/WinHotspot.Cli/contract.json) supplies request keys to validation, help and discovery. Append `?` to optional request keys. Register new response types in [WireJson](src/WinHotspot.Cli/CliOutput.cs) and exercise them through the published CLI. Reflection-based JSON serialization is disabled.

When changing the package version in [Directory.Build.props](Directory.Build.props), update the exact package reference in [the independent consumer](examples/Consumer/Consumer.csproj). Keep NuGet documentation in [the package quickstart](docs/nuget.md). The CLI, test scripts and repository instructions stay out of the library package. Generated artifacts belong under `artifacts/`.

## Release preparation

Run verification in a clean Windows checkout. Then run `./pack-release.ps1` to stage the tested self-contained x64 CLI, a framework-dependent x64 CLI, a cross-published ARM64 build, NuGet package, symbols and SHA-256 manifest under `artifacts/release`. ARM64 needs separate runtime testing. Keep hardware checks opt-in.

The Windows workflow verifies pull requests and main. A manual dispatch or version-matched v-prefixed tag also stages downloadable workflow artifacts. It has read-only repository permissions and cannot publish a GitHub Release or push a NuGet package. Check the exact tag, changelog, package, notices, checksums and compatibility evidence before distribution. Use trusted publishing and an approved release environment for future NuGet uploads.
