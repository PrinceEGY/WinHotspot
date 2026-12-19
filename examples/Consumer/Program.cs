using WinHotspot;

if (args is not ["--live"])
{
    // Exercise the packaged assembly without calling Windows networking.
    try { await using var invalid = await ManagedHotspot.StartAsync("", "fixture-only", cancellationToken: new CancellationToken(true)); }
    catch (HotspotException e) when (e.Code == "invalid_argument")
    {
        Console.WriteLine($"Package loaded on .NET {Environment.Version}. Validation passed.");
        return;
    }
    throw new InvalidOperationException("Expected validation error");
}

if (!Console.IsInputRedirected) throw new InvalidOperationException("Redirect the passphrase into stdin.");
var passphrase = Console.ReadLine() ?? throw new EndOfStreamException();
using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
await using var ap = await ManagedHotspot.StartAsync("OfflineDemo", passphrase, 2, stop.Token);
Console.WriteLine("Press Ctrl+C to stop.");
while (await Task.WhenAny(ap.Completion, Task.Delay(1000)) != ap.Completion)
    Console.WriteLine($"Clients: {ap.Clients.Status().ClientCount}");
Console.WriteLine(await ap.Completion);
