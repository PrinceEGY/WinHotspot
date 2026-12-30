using System.Text;
using System.Text.Json;
using WinHotspot;
using static CliOutput;
using static CommandCatalog;

internal sealed class Session(bool simulated, Stream? input = null)
{
    internal const int MaxRequestBytes = 64 * 1024;
    internal const int MaxWaitTimeoutMs = 30_000;
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private readonly LineReader reader = new(input ?? Console.OpenStandardInput(), MaxRequestBytes);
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
                token.ThrowIfCancellationRequested();
                if (owner?.Completion.IsCompleted == true)
                    throw OwnerStopped(await owner.Completion);
                var read = Task.Run(() => reader.ReadLineAsync(token), token);
                if (owner != null)
                {
                    await Task.WhenAny((Task)owner.Completion, read).WaitAsync(token);
                    if (owner.Completion.IsCompleted)
                        throw OwnerStopped(await owner.Completion);
                }
                var frame = await read.WaitAsync(token);
                if (frame.Kind == LineReadKind.Eof) return;
                bool stopping = false;
                try
                {
                    if (frame.Kind == LineReadKind.TooLong)
                        throw Invalid($"Request exceeds {MaxRequestBytes} bytes.");
                    JsonElement request;
                    try { request = ParseRequest(frame.Bytes.Span); }
                    finally { frame.Bytes.Span.Clear(); }
                    var op = Validate(request, simulated);
                    if (op == "stop")
                    {
                        stopping = true;
                        await Stop();
                        Reply(new StopResult("closed", controller?.ConnectionErrors ?? 0, controller?.CloseErrors ?? 0));
                        return;
                    }
                    Reply(await Execute(request, op, token));
                }
                catch (Exception e) when (!stopping && e is not (OperationCanceledException or IOException) &&
                    owner?.Completion.IsCompleted != true)
                {
                    Fail(e);
                }
            }
        }
        finally { await Stop(); }
    }

    private static Exception OwnerStopped(string reason) =>
        reason == "cancelled"
            ? new OperationCanceledException("Operation cancelled.")
            : new HotspotException("publisher_failed", reason);

    private async Task Stop()
    {
        if (owner != null)
        {
            var current = owner;
            owner = null;
            await current.DisposeAsync();
            var reason = await current.Completion;
            if (reason is not ("disposed" or "cancelled")) throw new HotspotException("publisher_failed", reason);
        }
        else controller?.Stop();
        links.Clear();
    }

    private static JsonElement ParseRequest(ReadOnlySpan<byte> bytes)
    {
        _ = StrictUtf8.GetCharCount(bytes);
        try
        {
            var request = JsonSerializer.Deserialize(bytes, Json.JsonElement);
            ValidateStrings(request);
            return request;
        }
        catch (InvalidOperationException)
        {
            throw new HotspotException("invalid_json", "Request contains an invalid Unicode surrogate.");
        }
    }

    private static void ValidateStrings(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                _ = element.GetString(); // Force deferred JSON unescaping before executing a command.
                break;
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    _ = property.Name;
                    ValidateStrings(property.Value);
                }
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                    ValidateStrings(item);
                break;
        }
    }

    private void RemoveLink(string device, FakeLink link)
    {
        if (links.TryGetValue(device, out var current) && ReferenceEquals(current, link))
            links.Remove(device);
    }

    private async Task<object> Execute(JsonElement q, string op, CancellationToken token)
    {
        string Str(string field) => q.GetProperty(field) is { ValueKind: JsonValueKind.String } value
            ? value.GetString()! : throw Invalid($"'{field}' must be a string.");
        Guid Id(string field) => Guid.TryParse(Str(field), out var id) ? id : throw Invalid($"'{field}' must be a UUID.");
        int Number(string field) => q.GetProperty(field) is { ValueKind: JsonValueKind.Number } value &&
            value.TryGetInt32(out var number) ? number : throw Invalid($"'{field}' must be a 32-bit integer.");
        long Int64(string field) => q.GetProperty(field) is { ValueKind: JsonValueKind.Number } value &&
            value.TryGetInt64(out var number) ? number : throw Invalid($"'{field}' must be a 64-bit integer.");
        int? Limit()
        {
            if (!q.TryGetProperty("limit", out var value) || value.ValueKind == JsonValueKind.Null) return null;
            var limit = Number("limit");
            return limit > 0 ? limit : throw Invalid("'limit' must be positive or null for automatic admission.");
        }

        if (op == "start")
        {
            if (controller != null) throw new HotspotException("busy", "Session already started. Use policy to change the limit.");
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

        var peers = controller ?? throw new HotspotException("closed", "Send start first in this same session process.");
        switch (op)
        {
            case "lookup": return peers.LookupClient(Str("address"));
            case "wait":
                var afterRevision = Int64("afterRevision");
                if (afterRevision < 0) throw Invalid("'afterRevision' must be nonnegative.");
                var timeoutMs = Number("timeoutMs");
                if (timeoutMs is < 1 or > MaxWaitTimeoutMs)
                    throw Invalid($"'timeoutMs' must be between 1 and {MaxWaitTimeoutMs}.");
                long revision;
                try
                {
                    revision = await peers.WaitForChangeAsync(afterRevision)
                        .WaitAsync(TimeSpan.FromMilliseconds(timeoutMs), token);
                }
                catch (TimeoutException) { revision = peers.RefreshRevision(); }
                if (peers.IsStopped && owner != null)
                    throw OwnerStopped(await owner.Completion.WaitAsync(token));
                return new WaitResult(revision, revision != afterRevision);
            case "policy": peers.SetLimit(Limit()); break;
            case "disconnect": peers.Disconnect(Id("sessionId")); break;
            case "block": peers.Block(Id("sessionId"), Number("seconds")); break;
            case "schedule": peers.Schedule(Id("sessionId"), Number("graceSeconds"),
                q.TryGetProperty("blockSeconds", out _) ? Number("blockSeconds") : 0); break;
            case "reschedule": peers.ReschedulePolicy(Id("sessionId"), Id("policyId"), Number("graceSeconds"),
                q.TryGetProperty("blockSeconds", out _) ? Number("blockSeconds") : 0); break;
            case "cancel" or "unblock":
                if (q.TryGetProperty("policyId", out _)) peers.CancelPolicy(Id("deviceId"), Id("policyId"));
                else peers.Unblock(Id("deviceId"));
                break;
            case "join":
                var device = Str("device");
                if (string.IsNullOrWhiteSpace(device)) throw Invalid("'device' must contain a non-whitespace character.");
                var address = PeerController.ParseAddress(Str("address")).ToString();
                await peers.ConnectAsync(device, () =>
                {
                    FakeLink link = null!;
                    link = new(address, () => RemoveLink(device, link));
                    links[device] = link;
                    return Task.FromResult<ILink>(link);
                });
                break;
            case "leave":
                var leaving = Str("device");
                if (!links.TryGetValue(leaving, out var link) || !link.Connected)
                    throw Invalid("No connected simulated device matches 'device'. Check status or send join first.");
                link.Leave();
                RemoveLink(leaving, link);
                break;
            case "advance":
                var seconds = Number("seconds");
                if (seconds is not (>= 1 and <= 86400)) throw Invalid("'seconds' must be between 1 and 86400.");
                now += 1000L * seconds;
                break;
        }
        return peers.Status();
    }

    private enum LineReadKind { Eof, Line, TooLong }
    private readonly record struct LineRead(LineReadKind Kind, Memory<byte> Bytes = default);

    private sealed class LineReader(Stream stream, int maxBytes)
    {
        private readonly byte[] buffer = new byte[4096];
        private readonly byte[] line = new byte[maxBytes + 4]; // Initial BOM and CR before LF.
        private int offset, count;
        private bool first = true;

        internal async Task<LineRead> ReadLineAsync(CancellationToken token)
        {
            int length = 0;
            while (true)
            {
                if (offset == count)
                {
                    offset = 0;
                    count = await stream.ReadAsync(buffer, token).ConfigureAwait(false);
                    if (count == 0) return Finish(length, eof: true);
                }
                var b = buffer[offset];
                buffer[offset++] = 0;
                if (b == '\n') return Finish(length, eof: false);
                // Saturate at one byte past capacity, draining the remainder without retaining it.
                if (length < line.Length) line[length++] = b;
                else length = line.Length + 1;
            }
        }

        private LineRead Oversized()
        {
            Array.Clear(line);
            return new(LineReadKind.TooLong);
        }

        private LineRead Finish(int length, bool eof)
        {
            bool initial = first;
            first = false;
            if (length > line.Length) return Oversized();
            int start = initial && line.AsSpan(0, length).StartsWith(Encoding.UTF8.Preamble) ? 3 : 0;
            if (eof && length == start) return new(LineReadKind.Eof);
            if (!eof && length > start && line[length - 1] == '\r') length--;
            return length - start > maxBytes ? Oversized()
                : new(LineReadKind.Line, line.AsMemory(start, length - start));
        }
    }

    private sealed class FakeLink(string address, Action onDispose) : ILink
    {
        private Action? left;
        public bool Connected { get; private set; } = true;
        public (string?, string?) ReadEndpoints() => (address, "192.0.2.1");
        public void Watch(Action disconnected) => left = disconnected;
        public void Leave() { Connected = false; left?.Invoke(); }
        public void Dispose() { Connected = false; onDispose(); }
    }
}
