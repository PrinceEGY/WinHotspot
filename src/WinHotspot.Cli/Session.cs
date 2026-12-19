using System.Net;
using System.Text.Json;
using WinHotspot;
using static CliOutput;
using static CommandCatalog;

internal sealed class Session(bool simulated)
{
    private ManagedHotspot? owner;
    private PeerController? controller;
    private readonly Dictionary<string, FakeLink> links = [];
    private long now;

    internal async Task Run(CancellationToken token)
    {
        try
        {
            while (true)
            {
                if (owner?.Completion.IsCompleted == true)
                    throw new HotspotException("publisher_failed", await owner.Completion);
                var read = Task.Run(Console.ReadLine);
                if (owner != null)
                {
                    await Task.WhenAny((Task)owner.Completion, read).WaitAsync(token);
                    if (owner.Completion.IsCompleted)
                        throw new HotspotException("publisher_failed", await owner.Completion);
                }
                var line = await read.WaitAsync(token);
                if (line == null) return;
                bool stopping = false;
                try
                {
                    var request = JsonSerializer.Deserialize<JsonElement>(line, Json);
                    var op = Validate(request, simulated);
                    if (op == "stop")
                    {
                        stopping = true;
                        await Stop();
                        Reply(new { state = "closed" });
                        return;
                    }
                    Reply(await Execute(request, op, token));
                }
                catch (Exception e) when (!stopping && e is not (OperationCanceledException or IOException))
                {
                    Fail(e);
                }
            }
        }
        finally { await Stop(); }
    }

    private async Task Stop()
    {
        if (owner != null)
        {
            await owner.DisposeAsync();
            var reason = await owner.Completion;
            owner = null;
            if (reason is not ("disposed" or "cancelled")) throw new HotspotException("publisher_failed", reason);
        }
        else controller?.Stop();
    }

    private async Task<object> Execute(JsonElement q, string op, CancellationToken token)
    {
        string Str(string field) => q.GetProperty(field) is { ValueKind: JsonValueKind.String } value
            ? value.GetString()! : throw Invalid();
        Guid Id(string field) => Guid.TryParse(Str(field), out var id) ? id : throw Invalid();
        int Number(string field) => q.GetProperty(field) is { ValueKind: JsonValueKind.Number } value &&
            value.TryGetInt32(out var number) ? number : throw Invalid();
        int? Limit() => !q.TryGetProperty("limit", out var value) || value.ValueKind == JsonValueKind.Null
            ? null : Number("limit") > 0 ? Number("limit") : throw Invalid();

        if (op == "start")
        {
            if (controller != null) throw new HotspotException("busy", "Session already started.");
            var ssid = Str("ssid");
            var pass = Str("passphrase");
            Guard.Ssid(ssid);
            Guard.Secret(pass);
            var limit = Limit();
            if (simulated) controller = new(limit, () => now);
            else
            {
                owner = await ManagedHotspot.StartAsync(ssid, pass, limit, token);
                controller = owner.Clients;
            }
        }

        var peers = controller ?? throw new HotspotException("closed", "Start the session first.");
        switch (op)
        {
            case "lookup": return new { sessionId = peers.Lookup(Str("address")) };
            case "policy": peers.SetLimit(Limit()); break;
            case "disconnect": peers.Disconnect(Id("sessionId")); break;
            case "block": peers.Block(Id("sessionId"), Number("seconds")); break;
            case "schedule": peers.Schedule(Id("sessionId"), Number("graceSeconds"),
                q.TryGetProperty("blockSeconds", out _) ? Number("blockSeconds") : 0); break;
            case "cancel" or "unblock": peers.Unblock(Id("deviceId")); break;
            case "join":
                var device = Str("device");
                if (string.IsNullOrWhiteSpace(device)) throw Invalid();
                if (!IPAddress.TryParse(Str("address"), out var address)) throw Invalid();
                await peers.ConnectAsync(device, () => Task.FromResult<ILink>(links[device] = new(address.ToString())));
                break;
            case "leave":
                if (!links.TryGetValue(Str("device"), out var link)) throw Invalid();
                link.Leave();
                break;
            case "advance":
                if (Number("seconds") is not (>= 1 and <= 86400)) throw Invalid();
                now += 1000L * Number("seconds");
                break;
        }
        return peers.Status();
    }

    private sealed class FakeLink(string address) : ILink
    {
        private Action? left;
        public bool Connected { get; private set; } = true;
        public (string?, string?) ReadEndpoints() => (address, "192.0.2.1");
        public void Watch(Action disconnected) => left = disconnected;
        public void Leave() => left?.Invoke();
        public void Dispose() => Connected = false;
    }
}
