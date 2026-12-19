using System.Net;

namespace WinHotspot;

/// <summary>Owns a set of connections. IDs have meaning only inside this publisher.</summary>
public sealed class PeerController
{
    private sealed class Peer
    {
        internal readonly Guid Id = Guid.NewGuid();
        internal readonly SemaphoreSlim Requests = new(1);
        internal Guid? Session;
        internal ILink? Link;
        internal string? Address;
        internal long? ReleaseAt;
        internal int Duration;
        internal long BlockUntil;
        internal int Retries;
        internal long Generation;
    }

    private readonly object gate = new();
    private readonly Dictionary<string, Peer> peers = new(StringComparer.Ordinal);
    private readonly Func<long> clock;
    private readonly Func<string?>? hostHint;
    private int? limit;
    private bool stopped;
    private int errors, closeErrors;
    private string? host;

    internal PeerController(int? limit, Func<long> clock, Func<string?>? hostHint = null)
    {
        this.clock = clock;
        this.hostHint = hostHint;
        SetLimit(limit);
    }

    private int Count => peers.Values.Count(p => p.Link != null);
    private bool Full => limit.HasValue && Count >= limit;
    private void Check()
    {
        if (stopped) throw new HotspotException("closed", "Session is closed.");
    }

    /// <summary>Null leaves capacity to the adapter. Lowering the limit preserves existing links.</summary>
    public void SetLimit(int? value)
    {
        if (value is <= 0) throw new HotspotException("invalid_argument", "Limit must be positive or automatic.");
        lock (gate) { Check(); limit = value; }
    }

    internal void Error() => Interlocked.Increment(ref errors);

    // Never dispose a WinRT object under the state lock. A close can trigger a callback.
    private void Close(ILink? link)
    {
        try { link?.Dispose(); }
        catch { Interlocked.Increment(ref closeErrors); }
    }

    private static ILink? Detach(Peer peer)
    {
        var old = peer.Link;
        peer.Link = null;
        peer.Session = null;
        peer.Address = null;
        peer.Generation++;
        return old;
    }

    private void Left(Peer peer, ILink link)
    {
        lock (gate)
        {
            if (!ReferenceEquals(peer.Link, link)) return;
            Detach(peer);
        }
        Close(link);
    }

    internal async Task ConnectAsync(string id, Func<Task<ILink>> acquire)
    {
        Peer peer;
        long generation;
        bool reject;
        Tick();
        lock (gate)
        {
            if (stopped || string.IsNullOrWhiteSpace(id)) return;
            if (!peers.TryGetValue(id, out peer!)) peers.Add(id, peer = new());
            if (peer.Link != null) return;
            reject = peer.BlockUntil > clock();
        }

        // Serialize same-device retries. Independent devices may complete in either order.
        await peer.Requests.WaitAsync().ConfigureAwait(false);
        ILink? owned = null;
        try
        {
            lock (gate)
            {
                if (stopped || peer.Link != null) return;
                generation = peer.Generation;
            }

            owned = await acquire().ConfigureAwait(false);
            Tick();
            bool Denied()
            {
                if (reject || peer.BlockUntil > clock())
                {
                    peer.Retries++;
                    return true;
                }
                return stopped || peer.Generation != generation || Full;
            }
            lock (gate)
                if (Denied()) return;

            var link = owned;
            int left = 0;
            link.Watch(() => { Interlocked.Exchange(ref left, 1); Left(peer, link); });
            var (address, local) = link.ReadEndpoints();
            if (!link.Connected) return;
            lock (gate)
            {
                if (Denied() || Volatile.Read(ref left) != 0) return;
                peer.Link = link;
                peer.Session = Guid.NewGuid();
                peer.Address = address;
                host ??= local;
                owned = null;
            }
        }
        catch { Error(); }
        finally
        {
            Close(owned);
            peer.Requests.Release();
        }
    }

    private static void Duration(int seconds)
    {
        if (seconds is < 1 or > 86400)
            throw new HotspotException("invalid_argument", "Duration must be 1–86400 seconds.");
    }

    private Peer Session(Guid id)
    {
        Check();
        return peers.Values.FirstOrDefault(p => p.Session == id)
            ?? throw new HotspotException("stale_session", "Connection is no longer active.");
    }

    /// <summary>Resolve only a unique active address. Retain the returned session ID for subsequent commands.</summary>
    public Guid Lookup(string address)
    {
        if (!IPAddress.TryParse(address, out var ip))
            throw new HotspotException("invalid_argument", "Expected an IP address.");
        Tick();
        RefreshAddresses();
        lock (gate)
        {
            Check();
            var matches = peers.Values.Where(p => p.Link != null && p.Address == ip.ToString()).ToArray();
            return matches.Length == 1 ? matches[0].Session!.Value :
                throw new HotspotException("no_unique_client", "Address is missing or ambiguous.");
        }
    }

    /// <summary>Disconnect immediately and cancel any scheduled release.</summary>
    public void Disconnect(Guid sessionId) => Release(sessionId, 0);

    /// <summary>Close this connection and reactively close retries for 1–86400 seconds.
    /// A phone may still associate briefly and occupy an adapter slot.</summary>
    public void Block(Guid sessionId, int seconds)
    {
        Duration(seconds);
        Release(sessionId, seconds);
    }

    private void Release(Guid sessionId, int seconds)
    {
        Tick();
        ILink? link;
        lock (gate)
        {
            var p = Session(sessionId);
            p.ReleaseAt = null;
            p.BlockUntil = clock() + seconds * 1000L;
            link = Detach(p);
        }
        Close(link);
    }

    /// <summary>Bind a policy to this device through early departure and rejoin. Zero block seconds just disconnects.</summary>
    public void Schedule(Guid sessionId, int graceSeconds, int blockSeconds = 0)
    {
        Duration(graceSeconds);
        if (blockSeconds != 0) Duration(blockSeconds);
        Tick();
        lock (gate)
        {
            var p = Session(sessionId);
            if (p.ReleaseAt != null) throw new HotspotException("scheduled", "Cancel the current schedule first.");
            p.ReleaseAt = clock() + graceSeconds * 1000L;
            p.Duration = blockSeconds;
        }
    }

    /// <summary>Clear a block or cancel a pending release by the publisher-local device ID.</summary>
    public void Unblock(Guid deviceId)
    {
        Tick();
        lock (gate)
        {
            Check();
            var p = peers.Values.FirstOrDefault(p => p.Id == deviceId)
                ?? throw new HotspotException("unknown_device", "Device is unknown in this run.");
            p.ReleaseAt = null;
            p.BlockUntil = 0;
        }
    }

    internal void Tick()
    {
        List<ILink> expired = [];
        lock (gate)
        {
            if (stopped) return;
            var now = clock();
            foreach (var p in peers.Values)
            {
                if (p.ReleaseAt is not long due || due > now) continue;
                p.ReleaseAt = null;
                p.BlockUntil = due + p.Duration * 1000L;
                if (Detach(p) is { } link) expired.Add(link);
            }
        }
        foreach (var link in expired) Close(link);
    }

    // DHCP can complete after the connection event. Query outside the lock, then verify ownership.
    private void RefreshAddresses()
    {
        (Peer Peer, ILink Link)[] current;
        lock (gate)
            current = peers.Values.Where(p => p.Link != null).Select(p => (p, p.Link!)).ToArray();
        foreach (var (peer, link) in current)
        {
            var (address, local) = link.ReadEndpoints();
            lock (gate)
            {
                if (!ReferenceEquals(peer.Link, link)) continue;
                peer.Address = address;
                host = local ?? host;
            }
        }
    }

    /// <summary>Refresh addresses and report current connections, pending policies and close errors.</summary>
    public ManagedStatus Status()
    {
        Tick();
        RefreshAddresses();
        var hint = Volatile.Read(ref host) == null ? hostHint?.Invoke() : null;
        lock (gate)
        {
            var now = clock();
            int Remaining(long? at) => (int)(Math.Max(0, (at ?? 0) - now + 999) / 1000);
            var devices = peers.Values.Where(p => p.Link != null || p.ReleaseAt != null || p.BlockUntil > now)
                .Select(p => new ManagedClient(p.Id, p.Session, p.Address, Remaining(p.ReleaseAt),
                    Remaining(p.BlockUntil), p.Retries)).ToArray();
            return new(stopped ? "closed" : "running", limit, Count, devices, errors, closeErrors,
                stopped ? null : host ?? hint);
        }
    }

    internal void Stop()
    {
        ILink?[] links;
        lock (gate)
        {
            stopped = true;
            links = peers.Values.Select(Detach).ToArray();
            peers.Clear();
        }
        foreach (var link in links) Close(link);
    }
}
