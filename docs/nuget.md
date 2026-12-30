# WinHotspot for .NET

WinHotspot provides an application-owned offline Wi-Fi Direct access point for ordinary Wi-Fi clients. The package contains the C# library and XML documentation. The standalone CLI is distributed separately.

## Reference the library

Once version 0.2.0 is available on NuGet, run `dotnet add package WinHotspot --version 0.2.0` in your Windows project. If you downloaded the package from [GitHub Releases](https://github.com/PrinceEGY/WinHotspot/releases), add its folder as a local NuGet source first.

Use a Windows target such as `net8.0-windows10.0.19041.0` or `net10.0-windows10.0.26100.0`. For compatibility down to Windows build 19041, set the runtime floor separately from the compile-time Windows SDK.

```xml
<PropertyGroup>
  <TargetFramework>net8.0-windows10.0.19041.0</TargetFramework>
  <SupportedOSPlatformVersion>10.0.19041.0</SupportedOSPlatformVersion>
</PropertyGroup>
```

To try a local build, run these commands in PowerShell 7.3+ from the repository root with the .NET 10 SDK installed. They create a fresh console project in a temporary directory and restore the local package. The default example validates input without using Windows networking.

```powershell
dotnet pack src/WinHotspot -c Release -o artifacts/packages
$feed = (Resolve-Path ./artifacts/packages).Path
$demo = [IO.Directory]::CreateTempSubdirectory('WinHotspotDemo-').FullName
Copy-Item examples/Consumer/Consumer.csproj, examples/Consumer/Program.cs -Destination $demo
$root = dotnet msbuild src/WinHotspot -getProperty:NuGetPackageRoot
$refs = Get-ChildItem $root -Directory -Filter 'microsoft.*.ref' |
    ForEach-Object { '--source'; $_.FullName }
dotnet restore $demo --source $feed @refs --packages "$demo/packages"
dotnet run --project $demo --no-restore
```

Expect a line ending in `Validation passed.` In your own Windows project, add a `PackageReference` to the same version of `WinHotspot` and include the local feed in your restore sources. Error NU1202 usually means the target lacks the Windows SDK version above.

## Check for conflicts

`ManagedHotspot.Discover()` reads publisher API availability and known conflicts. A null conflict flag means the check was inconclusive. The library never starts, stops or reconfigures Windows tethering.

`ManagedHotspot.Discover().ReportedMaxMobileApClients` is a nullable diagnostic hint from the system `netsh wlan show wirelesscapabilities` command. Run discovery off the UI thread. The probe waits up to three seconds and returns null for ambiguous, unsupported or unrecognized reports, including multiple Wi-Fi interfaces and localized field names. It runs only during explicit discovery. Leave `limit` null to allow automatic admission regardless of the reported value. Actual simultaneous capacity requires testing.

## Read the AP interface

After startup, call `owner.Clients.Status()` off the UI thread. `ApInterface?.State` can be `pending`, `ready`, `unknown` or `lost` while the publisher is running. When ready, use the current `HostAddress` and `ApInterface.Id`, `Ipv4Index`, `Ipv6Index` or scoped `LinkLocalAddress` as available. Refresh after network changes. A ready interface does not guarantee that a particular client sees the network or receives DNS settings.

`Channel` and `Band` are optional observations. `ManagedHotspot.Discover().BandSelectionSupported` is false. The driver chooses the channel. A `publisher_failed` exception with `Reason == "radio_unavailable"` indicates that Windows explicitly reported the radio unavailable.

## Offline Wi-Fi Direct

This example starts a **live** publisher. Supply the passphrase from private input. The cancellation token controls the whole lifetime. The completion reason also reports an unexpected stop.

```csharp
using WinHotspot;

static async Task<string> HostAsync(string secret, CancellationToken stop)
{
    await using var owner = await ManagedHotspot.StartAsync("OfflineDemo", secret, 2, stop);
    var seenSessions = new HashSet<Guid>();
    while (true)
    {
        var state = owner.Clients.Status();
        if (state.State == "closed") break;
        var current = state.Devices
            .Where(d => d.SessionId.HasValue)
            .ToDictionary(d => d.SessionId!.Value);
        foreach (var joined in current.Keys.Except(seenSessions))
            Console.WriteLine($"Joined session {joined} ({current[joined].Address ?? "pending DHCP"})");
        seenSessions = current.Keys.ToHashSet();
        await owner.Clients.WaitForChangeAsync(state.Revision, stop);
    }
    var result = await owner.Termination;
    Console.WriteLine($"Close errors {result.CloseErrors}, timed out {result.TimedOut}");
    return result.Reason;
}
```

Capture `owner.Clients.LookupClient(remoteAddress)` (or `Lookup(remoteAddress)` when only the session ID is needed) while the connection is current. Use its `SessionId` with `Disconnect`, `Block`, `Schedule` or `ReschedulePolicy`. An IP can be reassigned. A block closes handles reactively and cannot prevent association, guarantee capacity or replace application authentication. The software limit only controls admission of new handles. Turn off Windows Mobile Hotspot before starting a publisher.

Catch `HotspotException` for validation and policy failures. Inspect `Code` programmatically. Handle cancellation, timeouts and Windows exceptions separately. To stop by choice, cancel the owner's token or await `owner.DisposeAsync()` before awaiting `Termination`. Waiting for termination alone keeps a healthy owner running.

## Safe operations

`LookupClient` and `Lookup` accept canonical IPv4 and IPv4-mapped addresses. They fail if any admitted endpoint is unknown, membership changes or no unique current match exists. `LookupClient` returns the full `ManagedClient` snapshot (`DeviceId`, `SessionId`, `Address`, `MacAddress`, `PolicyId`, `GraceSeconds`, `BlockSeconds`, `RetryCloses`) under the same stable check, avoiding a separate `Status()` call. Skip the action on failure. A lookup cannot authenticate the caller. The optional `MacAddress` describes the current Wi-Fi Direct interface of the peer and can be randomized. Keep session and policy IDs for rescheduling, and device and policy IDs for cancellation.

```csharp
static (Guid DeviceId, Guid SessionId, Guid PolicyId)? ScheduleRelease(ManagedHotspot owner, string remoteAddress)
{
    var clients = owner.Clients;
    try
    {
        var client = clients.LookupClient(remoteAddress);
        var session = client.SessionId!.Value;
        var policy = clients.SchedulePolicy(session, graceSeconds: 5, blockSeconds: 30);
        return (client.DeviceId, session, policy);
    }
    catch (HotspotException e) when (e.Code is "no_unique_client" or "stale_session")
    {
        return null; // Skip this action. The address may already have a new owner.
    }
}
```

Keep the returned tuple with this publisher. Use `owner.Clients.ReschedulePolicy(sessionId, policyId, graceSeconds, blockSeconds)` to replace a pending schedule atomically. Supply the full desired cooldown and save the new policy ID. Invalid or stale replacements leave the existing timer alone. Duplicate schedules still return `scheduled`. To clear just that policy, use `owner.Clients.CancelPolicy(deviceId, policyId)`. An expired or replaced policy raises `stale_policy`. An evicted idle record returns `unknown_device`.

Controller methods synchronize state internally. Endpoint reads and closes can call Windows synchronously. The change waiter coalesces notifications and wakes on connection changes, policy updates, cooldown expiry and owner stop. Compare active session IDs across snapshots to detect joins. Read fresh snapshots separately for timers, addresses and interface changes.

The string `Completion` remains available. Inspect `Termination` for cleanup errors and timeout status. The 10-second cleanup deadline can return `stop_failed` with outstanding work. Ownership is retained until that work drains, potentially until process exit. Use the CLI if your host must be able to terminate a wedged owner. A clean managed close cannot establish physical disassociation.

## Windows permissions

For capability-restricted packaged hosts, declare `<DeviceCapability Name="proximity"/>` for [Wi-Fi Direct](https://learn.microsoft.com/en-us/uwp/api/windows.devices.wifidirect) in the package manifest as needed. The optional read-only [tethering conflict check](https://learn.microsoft.com/en-us/uwp/api/windows.networking.networkoperators.networkoperatortetheringmanager.createfromconnectionprofile) may be unavailable without `wiFiControl`. [AppContainer and full-trust requirements differ](https://learn.microsoft.com/en-us/windows/uwp/packaging/app-capability-declarations). The library cannot grant its host permissions. API presence cannot predict driver support or policy restrictions. Validate the intended deployment on the target hardware.

The global named ownership event coordinates cooperating desktop processes. A different Windows security context may receive `access_denied` instead of `busy`. Restricted AppContainer environments may lack access to that namespace. Full-trust desktop deployment is the primary target. Validate the host, driver and packaging combination separately.
