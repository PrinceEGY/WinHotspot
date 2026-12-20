# WinHotspot for .NET

WinHotspot provides an application-owned offline Wi-Fi Direct access point for ordinary Wi-Fi clients. The package contains the C# library and XML documentation. The standalone CLI is distributed separately.

## Reference the library

Use a Windows target such as `net8.0-windows10.0.19041.0` or `net10.0-windows10.0.26100.0`. For compatibility down to Windows build 19041, set the runtime floor separately from the compile-time Windows SDK.

```xml
<PropertyGroup>
  <TargetFramework>net8.0-windows10.0.19041.0</TargetFramework>
  <SupportedOSPlatformVersion>10.0.19041.0</SupportedOSPlatformVersion>
</PropertyGroup>
```

For a local build, run `dotnet pack src/WinHotspot -c Release -o artifacts/packages` from the repository root. Add that folder as a NuGet source and select the local prerelease of `WinHotspot` in your consuming project.

## Check for conflicts

`ManagedHotspot.Discover()` reads publisher API availability and known conflicts. A null conflict flag means the check was inconclusive. The library never starts, stops or reconfigures Windows tethering.

`ManagedHotspot.Discover().ReportedMaxMobileApClients` is a nullable diagnostic hint from the system `netsh wlan show wirelesscapabilities` command. Run discovery off the UI thread. The probe waits up to three seconds and returns null for ambiguous, unsupported or unrecognized reports, including multiple Wi-Fi interfaces and localized field names. It runs only during explicit discovery. Leave `limit` null to allow automatic admission regardless of the reported value. Actual simultaneous capacity requires testing.

## Offline Wi-Fi Direct

This example starts a **live** publisher. Supply the passphrase from private input. The cancellation token controls the whole lifetime. The completion reason also reports an unexpected stop.

```csharp
using WinHotspot;

static async Task<string> HostAsync(string secret, CancellationToken stop)
{
    await using var owner = await ManagedHotspot.StartAsync("OfflineDemo", secret, 2, stop);
    while (true)
    {
        var state = owner.Clients.Status();
        if (state.State == "closed") break;
        Console.WriteLine(state.ClientCount);
        await owner.Clients.WaitForChangeAsync(state.Revision);
    }
    var result = await owner.Termination;
    Console.WriteLine($"Close errors {result.CloseErrors}, timed out {result.TimedOut}");
    return result.Reason;
}
```

Capture `owner.Clients.Lookup(remoteAddress)` while the connection is current. Use its ID with `Disconnect`, `Block` or `Schedule`. An IP can be reassigned. A block closes handles reactively and cannot prevent association, guarantee capacity or replace application authentication. The software limit only controls admission of new handles. Turn off Windows Mobile Hotspot before starting a publisher.

Catch `HotspotException` for validation and policy failures. Inspect `Code` programmatically. Handle cancellation, timeouts and Windows exceptions separately.

## Safe operations

Lookup accepts canonical IPv4 and IPv4-mapped addresses. It fails if any admitted endpoint is unknown, membership changes or no unique current match exists. Skip the action on failure. A lookup cannot authenticate the caller. For delayed cancellation keep both IDs from the original decision.

```csharp
Guid policy = owner.Clients.SchedulePolicy(sessionId, graceSeconds: 5, blockSeconds: 30);
// If the application later reverses this decision
owner.Clients.CancelPolicy(deviceId, policy);
```

Cancellation by policy ID raises `stale_policy` if another policy replaced it. An idle record can be evicted and return `unknown_device`. The older `Unblock(deviceId)` intentionally clears any active policy.

Controller methods synchronize state internally. Endpoint reads and closes can synchronously call Windows. Avoid using them on a latency-sensitive UI thread. The change waiter coalesces notifications and wakes on stop. Countdown changes, DHCP updates and passive block expiry require a fresh snapshot.

The string `Completion` remains available. Inspect `Termination` for cleanup errors and timeout status. The 10-second cleanup deadline can return `stop_failed` with outstanding work. Ownership is retained until that work drains, potentially until process exit. Use the CLI if your host must be able to terminate a wedged owner. A clean managed close cannot establish physical disassociation.

## Windows permissions

For capability-restricted packaged hosts, declare `<DeviceCapability Name="proximity"/>` for [Wi-Fi Direct](https://learn.microsoft.com/en-us/uwp/api/windows.devices.wifidirect) in the package manifest as needed. The optional read-only [tethering conflict check](https://learn.microsoft.com/en-us/uwp/api/windows.networking.networkoperators.networkoperatortetheringmanager.createfromconnectionprofile) may be unavailable without `wiFiControl`. [AppContainer and full-trust requirements differ](https://learn.microsoft.com/en-us/windows/uwp/packaging/app-capability-declarations). The library cannot grant its host permissions. API presence cannot predict driver support or policy restrictions. Validate the intended deployment on the target hardware.

The global named ownership event coordinates cooperating desktop processes. A different Windows security context may receive `access_denied` instead of `busy`. Restricted AppContainer environments may lack access to that namespace. Full-trust desktop deployment is the primary target. Validate the host, driver and packaging combination separately.
