# WinHotspot

**Host an offline Wi-Fi network on Windows and manage each device’s connection from your app.** WinHotspot uses Wi-Fi Direct legacy mode so ordinary Wi-Fi devices can join with an SSID and passphrase. Use the C# library or run the standalone CLI from Python, PowerShell or any language with subprocess support.

I built WinHotspot because I couldn’t disconnect or temporarily block individual devices on my Windows hotspot.

Your app decides when a device has finished its turn. WinHotspot tracks the connection, runs the timers and handles reconnect attempts.

- **Upload kiosk.** After the kiosk saves a file, give the phone five seconds to display a confirmation, then close its connection and apply a 30-second reconnect cooldown.
- **School lab attendance.** Students join the instructor’s offline network and sign in through your attendance app. Once the app verifies a student’s identity and records the check-in, it can ask WinHotspot to disconnect that phone while classmates finish signing in.

## What WinHotspot adds to native Wi-Fi Direct

**WinHotspot** uses the native Windows APIs to [host an offline network](https://learn.microsoft.com/en-us/uwp/api/windows.devices.wifidirect.wifidirectlegacysettings?view=winrt-26100) and [close individual connections](https://learn.microsoft.com/en-us/uwp/api/windows.devices.wifidirect.wifidirectdevice?view=winrt-26100). It handles session tracking, timers and client limits for you. Choose [Windows Mobile Hotspot](https://learn.microsoft.com/en-us/uwp/api/windows.networking.networkoperators.networkoperatortetheringmanager?view=winrt-26100) if you need Internet sharing.

| Feature | **WinHotspot (ours)** | Native Wi-Fi Direct API | Windows Mobile Hotspot API |
|---|:---:|:---:|:---:|
| Host an offline hotspot with an SSID and passphrase | ✅ | ✅ | ❌ |
| Close an individual managed connection | ✅ | ✅ | ❌ |
| List clients tracked by the owner | ✅ | ❌ | ✅ |
| Look up a unique session ID by IP address | ✅ | ❌ | ❌ |
| Schedule a disconnect after a grace period | ✅ | ❌ | ❌ |
| Temporarily block individual devices | ✅ | ❌ | ❌ |
| Change the software client limit while running | ✅ | ❌ | ❌ |
| Control the hotspot from scripts using a JSON CLI | ✅ | ❌ | ❌ |
| Share an Internet connection | ❌ | ❌ | ✅ |

✅ Built in · ❌ Not built in

## What “block” actually does

**A block is a reactive cooldown. A device can still associate.** WinHotspot closes the current device handle. During the cooldown it acquires and closes handles for retries from the same Windows device identity. Simply ignoring a request proved insufficient in the original single-phone experiment.

- A retry can briefly consume a hardware slot. A successful command or a higher `retryCloses` count cannot confirm that the device disconnected or that another client can join.
- A changed device identity can bypass the cooldown. All policies expire when the publisher stops. Enforce authentication and access control in your application.
- A positive `limit` caps newly admitted handles. Lowering it leaves current connections alone. Automatic (`null`) removes the software cap. Physical capacity remains unknown.
- Each connection gets a new `sessionId`. A `deviceId` is scoped to one publisher and follows the Windows device identity. Capture the session ID while handling a request. Never target a later connection by reusing the old IP.

## Choose a distribution

The [GitHub Releases page](https://github.com/PrinceEGY/WinHotspot/releases) lists published downloads. For an unpublished version, use the source build below.

| For | Choose |
|---|---|
| Windows .NET applications | The [WinHotspot NuGet package](docs/nuget.md) for .NET 8 or later |
| Scripts and other applications | The `win-x64` CLI ZIP with its own runtime |
| Windows x64 with .NET 10 installed | The smaller `win-x64-framework` CLI ZIP |
| Windows on ARM | The experimental `win-arm64` CLI ZIP, cross-built only |
| Python 3.9+ | The [asyncio client](docs/python.md) plus a CLI ZIP |

Check the downloaded file with `Get-FileHash -Algorithm SHA256` against the release's `SHA256SUMS.txt`. Extract the CLI ZIP, open PowerShell in that directory and run `./WinHotspot.Cli.exe help`.

## Try it without touching the radio

From the repository root on Windows, use the .NET 10 SDK to build a self-contained x64 CLI. If you already have the executable, set `$cli` to its path and skip the build.

```powershell
dotnet publish src/WinHotspot.Cli -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -o artifacts/win-x64
$cli = './artifacts/win-x64/WinHotspot.Cli.exe'
& $cli help
& $cli help schedule
& $cli describe
```

This PowerShell example simulates two phones competing for one slot. The passphrase is a test fixture. Simulation never starts a publisher.

```powershell
@(
    '{"v":1,"op":"start","ssid":"Demo","passphrase":"fixture-only","limit":1}'
    '{"v":1,"op":"join","device":"A","address":"192.0.2.2"}'
    '{"v":1,"op":"join","device":"B","address":"192.0.2.3"}'
    '{"v":1,"op":"leave","device":"A"}'
    '{"v":1,"op":"join","device":"B","address":"192.0.2.3"}'
    '{"v":1,"op":"stop"}'
) | & $cli session --simulate
```

Read `data.clientCount` and `data.devices` after each request. B's first attempt leaves A connected. Once A leaves, B's next attempt succeeds. Each response describes the controller's state.

Use `help <operation> --json` to inspect one request schema offline. For startup issues, rejected requests and recovery, see [troubleshooting](docs/protocol.md#troubleshooting).

## Use it in an application

### C# and .NET

Reference [the library project](src/WinHotspot/WinHotspot.csproj) or build a local NuGet package with `dotnet pack src/WinHotspot -c Release -o artifacts/packages`. Target `net8.0-windows10.0.19041.0` or a compatible later .NET version. See the [package quickstart](docs/nuget.md) and [sample consumer](examples/Consumer/Program.cs).

In a live managed session, pass the existing owner to application code. This schedules the kiosk policy above. A missing or ambiguous address, incomplete endpoint information and a stale session raise `HotspotException`. Skip the operation on failure. Resolving the IP again later could identify another device.

```csharp
using WinHotspot;

static async Task HandleUploadAsync(ManagedHotspot owner, string remoteAddress, Func<Task> saveUpload)
{
    Guid session = owner.Clients.Lookup(remoteAddress);
    await saveUpload();
    owner.Clients.Schedule(session, graceSeconds: 5, blockSeconds: 30);
}
```

Use `LookupClient` for the current session and timer details in one call. Save the ID returned by `SchedulePolicy` to change a pending release with `ReschedulePolicy(sessionId, policyId, ...)`. Save the new ID after a successful change. To cancel a schedule or cooldown, use `CancelPolicy(deviceId, policyId)`.

Use `WaitForChangeAsync(snapshot.Revision)` or the CLI's bounded `wait` operation to monitor managed changes, including cooldown expiry. Compare active session IDs across snapshots to detect joins. See the [.NET guide](docs/nuget.md).

### Python, PowerShell, Node.js and other subprocess hosts

Use the standalone EXE. The [asyncio client](examples/winhotspot.py) serializes exchanges, validates replies and discards the child after a timeout. Copy the module or install it locally with `python -m pip install .` from the repository root. The [Python guide](docs/python.md) covers a clean environment, cancellation and recovery. The CLI executable is separate.

These examples simulate by default. Use Python 3.9+, PowerShell 7.3+ or Node.js 20+. Pass the path to your executable if it is outside the default build directory.

```powershell
python examples/session.py --exe $cli
./examples/session.ps1 -Exe $cli
node examples/session.mjs $cli
```

Launch one `session` process. Send `start` over private stdin, flush each JSON line and read one reply. Keep stdin open while hosting. Send `status` through the same pipe. Sending `stop` or closing stdin ends the AP. Keep passphrases out of command arguments and request logs.

See the [v1 protocol](docs/protocol.md) for fields, error codes and migration. `describe` works offline. `capabilities --json` checks the publisher API and conflicts. It also reports Windows' Mobile AP client maximum in `reportedMaxMobileApClients` when available. In C# use `ManagedHotspot.Discover().ReportedMaxMobileApClients`. This nullable hint never changes the software limit or guarantees usable Wi-Fi Direct capacity.

## Check the local interface

Read `owner.Clients.Status().ApInterface` or the CLI snapshot's `apInterface` for local readiness, interface GUID, IPv4 and IPv6 indexes, scoped link-local address, channel and band. These observations can be unavailable. The driver selects the channel. A ready interface can still be invisible to a phone. See [interface states and troubleshooting](docs/protocol.md#ap-interface).

## Windows requirements and testing

WinHotspot targets Windows build 19041 or later and requires a compatible Wi-Fi Direct adapter and driver. See [host permissions](docs/nuget.md). Windows gives Mobile Hotspot priority. Turn it off before hosting. WinHotspot checks for visible conflicts and never changes Windows tethering settings.

**Hardware coverage.** [Two-phone transfer tests](docs/compatibility.md#two-phone-transfer-test) covered one adapter and driver on a pre-release build. Physical slot recovery and cross-adapter behavior still need [hardware validation](docs/validation.md). Use application authentication for local services. A cooldown can only react to connection requests.

Run `./verify.ps1` with PowerShell 7.3+, the .NET 10 SDK and Python 3.9+ to build, test, pack and check the examples without changing network settings. Use `-Python PATH` to select an interpreter. See the [compatibility matrix](docs/compatibility.md), [changelog](CHANGELOG.md) and [security guidance](SECURITY.md).

[Architecture and contributing](CONTRIBUTING.md) · [Agent integration](AGENTS.md) · [MIT License](LICENSE)
