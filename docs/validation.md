# Hardware validation checklist

These are opt-in live tests. They can disconnect clients and change Windows settings. Use a test PC, isolated phones and a disposable network. Record OS build, app packaging, Wi-Fi adapter and driver version, API results, timings and observed connectivity. Redact secrets and device identifiers. Preserve previous settings securely for restoration.

1. Run `capabilities --json` in the intended host environment. Record publisher API presence, any unknown conflict flags and the optional `reportedMaxMobileApClients` hint separately from observed simultaneous transfers. If Windows Mobile Hotspot is already active, check that it is detected and leave it untouched.
2. With Windows Mobile Hotspot off, run a private `session` pipe or the example scripts with their live flag. Check the SSID on an ordinary phone, acquire an IPv4 address and verify local traffic with an independent test endpoint. No Internet sharing is expected. Record hostAddress and reported session IDs.
3. While hosting, verify that a second WinHotspot publisher reports busy. Confirm the original client can still transfer data. Stop the first publisher and check that a fresh owner can start.
4. With limit 2 connect A and B and monitor continuous traffic from B. Disconnect A, then reconnect it. Verify the new session ID, rejection of stale commands and uninterrupted B traffic. Repeat with a timed block. Force several retries, check retryCloses and closeErrors, test unblock, then repeat through natural expiry. Measure time to actual slot reuse by a third phone.
5. Schedule release with grace. Have A leave early, try rejoining before and after the deadline and reassign its IP to another client if possible. Confirm B is unaffected. Test cancellation, limit 1, limit 2 and automatic up to actual adapter capacity. Repeat with randomized addresses and a different driver.
6. Check stop, EOF, Ctrl+C during startup and use, launcher crash and external takeover from Windows Settings. Verify that the SSID disappears, handles drain and another owner can start. Record any delayed teardown, stalled callback or unexpected denial.

The earlier single-phone Intel AC 3165 prototype observed successful retry closure and rejoin after expiry. Dropping a request alone was insufficient. The [two-phone results](compatibility.md#two-phone-transfer-test) cover a single adapter and driver. Actual slot recovery with another client and compatibility across adapters remain open. Automated checks still use fake handles and subprocess simulation.

## Interface and peer diagnostics

Before a phone joins, compare raw `status` with the Windows WLAN group-owner role, interface GUID, IP indexes and preferred addresses. Include an adapter whose station and owner have identical or localized descriptions. Check `capabilities` before, during and after hosting. Compare the channel after restarting. Leave driver settings unchanged. A reported channel with no frequency can have a null band.

If a phone joins, compare `lookup` and `status` for the same session. Check whether Windows supplies a matching Wi-Fi Direct interface address and whether it clears on departure. Record only presence and agreement. Test DNS provisioning separately from numeric IP connectivity.

On a test machine reserved for reset testing, compare raw CLI, native group-owner state and application UI during a manual adapter reset. Check for `lost` after confirmed disappearance, `unknown` on denied queries, or a terminal publisher event. Confirm old indexes and addresses are cleared before accepting a replacement. Restore the original settings.

## Recording future runs

For each device pair, record repetitions, transfer success, interruption duration, time from close request to lost connectivity, time to third-device admission, and whether the unaffected transfer completed. Record failures and retries separately. Test a desktop console, a desktop UI host and any intended packaged deployment. Include rapid reconnects, sleep/resume, simultaneous arrivals and shutdown with acquisitions pending.

| Build and driver | Host type | Phone models and OS | Scenario and attempts | A traffic | B interruptions | C admission delay | Cleanup outcome |
|---|---|---|---|---|---|---|---|
| Pending | | | | | | | |

A passing isolation run requires no unintended disconnect or failed transfer on B. A passing recovery run requires a successful independent connection and transfer from C. Publish the measured timings and avoid extrapolating capacity to other adapters.
