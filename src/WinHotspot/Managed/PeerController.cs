using System.Net;
using System.Security.Cryptography;
using System.Runtime.InteropServices;

namespace WinHotspot;

/// <summary>Owns a set of connections. IDs have meaning only inside this publisher.</summary>
public sealed class PeerController
{
    private sealed class Peer(Guid id)
    {
        internal readonly Guid Id = id;
        internal readonly SemaphoreSlim Requests = new(1);
        internal Guid? Session;
        internal ILink? Link;
        internal Guid? PolicyId;
        internal long? ReleaseAt;
        internal int Duration;
        internal long? BlockUntil;
        // Explicit cancellation lifts an in-flight rejection. Timer expiry does not.
        internal long UnblockGeneration;
        internal int Retries;
        internal long Generation;
        internal int Pending;
        internal TaskCompletionSource? Closing;
        internal long LastSeen;
    }

    // Preserve publisher-local device IDs across idle eviction without retaining native IDs forever.
    private readonly byte[] identityKey = RandomNumberGenerator.GetBytes(32);
    private Guid DeviceId(string id) =>
        new(HMACSHA256.HashData(identityKey, MemoryMarshal.AsBytes(id.AsSpan())).AsSpan(0, 16));

    private readonly object gate = new();
    private readonly Dictionary<string, Peer> peers = new(StringComparer.Ordinal);
    private readonly Func<long> clock;
    private readonly DirectInterfaces? interfaces;
    private int? limit;
    private bool stopped;
    private int errors, closeErrors;
    private long membership, revision;
    private TaskCompletionSource<long>? changed;

    // Called only under gate. Coalesce updates without invoking consumers on Windows callback threads.
    private void Changed()
    {
        revision++;
        changed?.TrySetResult(revision);
        changed = null;
    }

    /// <summary>Wait for a managed connection, policy or cooldown-expiry change since a snapshot, then refresh Status.
    /// Does not signal DHCP changes or per-second countdown ticks. Returns immediately on stop.</summary>
    /// <param name="afterRevision">The nonnegative <see cref="ManagedStatus.Revision"/> from the last snapshot.</param>
    /// <param name="cancellationToken">Cancels this wait only. The publisher keeps running.</param>
    /// <returns>The current revision. Changes can be coalesced. Stop waiting when the snapshot state is closed.</returns>
    public Task<long> WaitForChangeAsync(long afterRevision, CancellationToken cancellationToken = default)
    {
        Tick();
        lock (gate)
        {
            if (stopped || afterRevision != revision) return Task.FromResult(revision);
            changed ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
            return changed.Task.WaitAsync(cancellationToken);
        }
    }

    // The wait timeout can race the automatic timer callback at a policy deadline.
    internal long RefreshRevision()
    {
        Tick();
        lock (gate) return revision;
    }

    internal bool IsStopped { get { lock (gate) return stopped; } }

    private int pending, nativeWork;
    private readonly TaskCompletionSource drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal Task Drained => drained.Task;
    internal int CloseErrors => Volatile.Read(ref closeErrors);
    internal int ConnectionErrors => Volatile.Read(ref errors);
    private readonly Timer? timer;
    private bool timerRunning;

    private void CheckDrain()
    {
        if (stopped && pending == 0 && nativeWork == 0) drained.TrySetResult();
    }

    // Only live owners run timers. Reschedule under gate to avoid losing an earlier deadline.
    private void Arm()
    {
        if (timer == null || timerRunning || stopped) return;
        // Grace and cooldown are mutually exclusive phases of one policy.
        var next = peers.Values.Min(p => p.ReleaseAt ?? p.BlockUntil);
        timer.Change(next.HasValue ? Math.Max(0, next.Value - clock()) : Timeout.Infinite, Timeout.Infinite);
    }

    private void OnTimer(object? state)
    {
        lock (gate)
        {
            if (timerRunning || stopped) return;
            timerRunning = true;
        }
        try { Tick(); }
        finally { lock (gate) { timerRunning = false; Arm(); } }
    }

    internal int RetainedCount { get { lock (gate) return peers.Count; } }

    // History is only a convenience. Never evict a live policy, close, or queued acquisition.
    private void TrimHistory()
    {
        if (peers.Count < 256) return;
        var idle = peers.Where(e => e.Value is { Link: null, ReleaseAt: null, BlockUntil: null, Pending: 0, Closing: null })
            .OrderBy(e => e.Value.LastSeen).ToArray();
        foreach (var entry in idle.Take(Math.Max(0, idle.Length - 192))) peers.Remove(entry.Key);
    }

    internal PeerController(int? limit, Func<long> clock, DirectInterfaces? interfaces = null, bool automaticTimers = false)
    {
        this.clock = clock;
        this.interfaces = interfaces;
        SetLimit(limit);
        if (automaticTimers) timer = new Timer(OnTimer);
    }

    private int Count => peers.Values.Count(p => p.Link != null);
    private bool Full => limit.HasValue && Count >= limit;
    private void Check()
    {
        if (stopped) throw new HotspotException("closed", "Session is closed.");
    }

    /// <summary>Change the admission limit immediately without restarting or evicting existing clients.</summary>
    /// <param name="value">Positive handle count, or null to remove the software limit.</param>
    /// <exception cref="HotspotException">The limit is not positive or the controller has closed.</exception>
    public void SetLimit(int? value)
    {
        if (value is <= 0) throw new HotspotException("invalid_argument", "Limit must be positive or automatic.");
        lock (gate)
        {
            Check();
            if (limit == value) return;
            limit = value;
            Changed();
        }
    }

    internal void Error() => Interlocked.Increment(ref errors);

    // Never dispose a WinRT object under the state lock. A close can trigger a callback.
    private void Close(ILink? link)
    {
        try { link?.Dispose(); }
        catch { Interlocked.Increment(ref closeErrors); }
    }

    private ILink? Detach(Peer peer)
    {
        var old = peer.Link;
        peer.Link = null;
        peer.Session = null;
        if (old != null)
        {
            membership++;
            Changed();
            nativeWork++;
            peer.Closing = new(TaskCreationOptions.RunContinuationsAsynchronously);
            peer.LastSeen = clock();
        }
        return old;
    }

    private void CloseDetached(Peer peer, ILink link)
    {
        Close(link);
        lock (gate)
        {
            peer.Closing!.TrySetResult();
            peer.Closing = null;
            nativeWork--;
            CheckDrain();
        }
    }

    private void Left(Peer peer, ILink link)
    {
        lock (gate)
        {
            if (!ReferenceEquals(peer.Link, link)) return;
            Detach(peer);
        }
        CloseDetached(peer, link);
    }

    internal async Task ConnectAsync(string id, Func<Task<ILink>> acquire)
    {
        Peer peer;
        long generation;
        bool blockedAtArrival;
        Tick();
        lock (gate)
        {
            if (stopped || string.IsNullOrWhiteSpace(id)) return;
            if (pending >= 256) { Error(); return; }
            if (!peers.TryGetValue(id, out peer!))
            {
                TrimHistory();
                peers.Add(id, peer = new(DeviceId(id)));
            }
            if (peer.Pending >= 16) { Error(); return; }
            peer.LastSeen = clock();
            pending++;
            peer.Pending++;
            generation = peer.Generation;
            blockedAtArrival = peer.BlockUntil > clock();
        }

        await peer.Requests.WaitAsync().ConfigureAwait(false);
        ILink? owned = null;
        try
        {
            ILink? previous;
            lock (gate)
            {
                if (stopped) return;
                previous = peer.Link;
            }
            if (previous != null)
            {
                bool connected;
                try { connected = previous.Connected; }
                catch
                {
                    // A concurrent departure may already have disposed the old device.
                    lock (gate) { if (ReferenceEquals(peer.Link, previous)) throw; }
                    connected = false;
                }
                lock (gate)
                    if (connected && ReferenceEquals(peer.Link, previous)) return;
                Left(peer, previous);
            }

            Task? closing;
            lock (gate) closing = peer.Closing?.Task;
            if (closing != null) await closing.ConfigureAwait(false);
            Tick();
            bool reject;
            long unblockGen;
            lock (gate)
            {
                if (stopped || peer.Link != null) return;
                reject = peer.BlockUntil > clock();
                unblockGen = peer.UnblockGeneration;
                // Never start a stale acquisition against a newly eligible connection.
                if (!reject && (blockedAtArrival || peer.Generation != generation)) return;
            }

            owned = await acquire().ConfigureAwait(false);
            Tick();
            bool Denied()
            {
                if ((reject && peer.UnblockGeneration == unblockGen) || peer.BlockUntil > clock())
                {
                    peer.Retries++;
                    Changed();
                    return true;
                }
                return stopped || peer.Generation != generation || Full;
            }
            lock (gate)
                if (Denied()) return;

            var link = owned;
            int left = 0;
            link.Watch(() => { Interlocked.Exchange(ref left, 1); Left(peer, link); });
            if (!link.Connected) return;
            Tick();
            lock (gate)
            {
                if (Denied() || Volatile.Read(ref left) != 0) return;
                peer.Link = link;
                peer.Session = Guid.NewGuid();
                membership++;
                Changed();
                owned = null;
            }
        }
        catch (OperationCanceledException) when (Volatile.Read(ref stopped)) { }
        catch { Error(); }
        finally
        {
            Close(owned);
            peer.Requests.Release();
            lock (gate)
            {
                peer.Pending--;
                pending--;
                CheckDrain();
            }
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
    /// <param name="address">Current canonical IPv4 address, optionally prefixed with <c>::ffff:</c>.</param>
    /// <returns>The current session ID. A reconnect invalidates it.</returns>
    /// <exception cref="HotspotException">Check <see cref="HotspotException.Code"/> for invalid_argument,
    /// no_unique_client or closed. Skip the mutation when the address cannot be correlated safely.</exception>
    public Guid Lookup(string address) => Lookup(ParseAddress(address));

    internal static IPAddress ParseAddress(string address)
    {
        if (IPAddress.TryParse(address, out var ip))
        {
            if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
            if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork &&
                (address == ip.ToString() || address.Equals($"::ffff:{ip}", StringComparison.OrdinalIgnoreCase)))
                return ip;
        }
        throw new HotspotException("invalid_argument", "Expected canonical IPv4 or an IPv4-mapped address.");
    }

    /// <summary>Resolve a current IPv4 endpoint. Fails closed during membership changes or incomplete DHCP.</summary>
    /// <param name="address">Current IPv4 or IPv4-mapped peer address from the application connection.</param>
    /// <returns>The session ID to capture before starting delayed work.</returns>
    /// <exception cref="ArgumentNullException">The address is null.</exception>
    /// <exception cref="HotspotException">The address is unsupported, lookup is inconclusive or the controller has closed.</exception>
    public Guid Lookup(IPAddress address) => LookupClient(address).SessionId!.Value;

    /// <summary>Resolve a unique active address and return the client's current snapshot fields.</summary>
    /// <param name="address">Current canonical IPv4 address, optionally prefixed with <c>::ffff:</c>.</param>
    /// <returns>The matched client with its current <see cref="ManagedClient.SessionId"/>, <see cref="ManagedClient.DeviceId"/> and policy state.</returns>
    /// <exception cref="HotspotException">Check <see cref="HotspotException.Code"/> for invalid_argument,
    /// no_unique_client or closed. Skip the mutation when the address cannot be correlated safely.</exception>
    public ManagedClient LookupClient(string address) => LookupClient(ParseAddress(address));

    /// <summary>Resolve a current IPv4 endpoint to its client record. Fails closed during membership changes or incomplete DHCP.</summary>
    /// <param name="address">Current IPv4 or IPv4-mapped peer address from the application connection.</param>
    /// <returns>The matched client with a non-null <see cref="ManagedClient.SessionId"/> and canonical IPv4 <see cref="ManagedClient.Address"/>.</returns>
    /// <exception cref="ArgumentNullException">The address is null.</exception>
    /// <exception cref="HotspotException">The address is unsupported, lookup is inconclusive or the controller has closed.</exception>
    public ManagedClient LookupClient(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        var target = ParseAddress(address.ToString()).ToString();
        Tick();
        var snapshot = Observe();
        var matches = snapshot.Endpoints.Where(e => e.Address == target).ToArray();
        // DHCP can change an unrelated link without changing membership. Confirm the
        // whole observation outside the lock before accepting the captured session.
        if (matches.Length == 1 && snapshot.Endpoints.All(e => e.Address != null) &&
            snapshot.Endpoints.All(e => Read(e.Link) == (e.Address, e.Local)))
        {
            Tick();
            lock (gate)
            {
                Check();
                if (membership == snapshot.Version &&
                    peers.Values.FirstOrDefault(p => p.Session == matches[0].Session) is { } peer)
                    return ToClient(peer, target, clock());
            }
        }
        lock (gate) Check();
        throw new HotspotException("no_unique_client", "Address is missing, changing or ambiguous.");
    }

    /// <summary>Close the current handle and cancel any scheduled release. The phone may rejoin immediately.</summary>
    /// <param name="sessionId">Active connection ID captured at lookup time.</param>
    /// <exception cref="HotspotException">The session is stale or the controller has closed.</exception>
    public void Disconnect(Guid sessionId) => Release(sessionId, 0);

    /// <summary>Close this connection and reactively close retries for 1–86400 seconds.
    /// A phone may still associate briefly and occupy an adapter slot.</summary>
    /// <param name="sessionId">Active connection ID. This replaces any pending schedule.</param>
    /// <param name="seconds">Cooldown duration from 1 to 86400 seconds.</param>
    /// <exception cref="HotspotException">Invalid duration, stale session or closed controller.</exception>
    public void Block(Guid sessionId, int seconds) => BlockPolicy(sessionId, seconds);

    /// <summary>Apply a reactive block and return its ID for conditional cancellation.</summary>
    /// <param name="sessionId">Active connection ID. Capture its device ID before blocking.</param>
    /// <param name="seconds">Cooldown duration from 1 to 86400 seconds.</param>
    /// <returns>The policy ID for <see cref="CancelPolicy"/>.</returns>
    /// <exception cref="HotspotException">Invalid duration, stale session or closed controller.</exception>
    public Guid BlockPolicy(Guid sessionId, int seconds)
    {
        Duration(seconds);
        return Release(sessionId, seconds);
    }

    private Guid Release(Guid sessionId, int seconds)
    {
        var policyId = seconds == 0 ? Guid.Empty : Guid.NewGuid();
        Tick();
        ILink? link;
        Peer p;
        lock (gate)
        {
            p = Session(sessionId);
            p.Generation++;
            p.PolicyId = seconds == 0 ? null : policyId;
            p.ReleaseAt = null;
            p.BlockUntil = seconds == 0 ? null : clock() + seconds * 1000L;
            link = Detach(p);
            Arm();
        }
        CloseDetached(p, link!);
        return policyId;
    }

    /// <summary>Bind a policy to this device through early departure and rejoin. Zero block seconds just disconnects.</summary>
    /// <param name="sessionId">Active connection ID at the time of scheduling.</param>
    /// <param name="graceSeconds">Delay before release from 1 to 86400 seconds.</param>
    /// <param name="blockSeconds">Reactive cooldown after release from 0 to 86400 seconds.</param>
    /// <exception cref="HotspotException">Invalid duration, stale session, existing schedule or closed controller.</exception>
    public void Schedule(Guid sessionId, int graceSeconds, int blockSeconds = 0) =>
        SchedulePolicy(sessionId, graceSeconds, blockSeconds);

    /// <summary>Schedule a release and return its ID. It survives the transition from grace to cooldown.</summary>
    /// <param name="sessionId">Active connection ID. The schedule follows the device across reconnects.</param>
    /// <param name="graceSeconds">Delay before release from 1 to 86400 seconds.</param>
    /// <param name="blockSeconds">Reactive cooldown after release from 0 to 86400 seconds.</param>
    /// <returns>The policy ID for <see cref="CancelPolicy"/>.</returns>
    /// <exception cref="HotspotException">Invalid duration, stale session, existing schedule or closed controller.</exception>
    public Guid SchedulePolicy(Guid sessionId, int graceSeconds, int blockSeconds = 0) =>
        SetSchedule(sessionId, null, graceSeconds, blockSeconds);

    /// <summary>Atomically replace a pending scheduled release for the current session and matching policy ID.
    /// Rotates the policy ID and leaves the existing timer untouched on any validation or staleness error.</summary>
    /// <param name="sessionId">Active connection ID.</param>
    /// <param name="policyId">Current pending schedule policy ID from <see cref="SchedulePolicy"/> or a prior reschedule.</param>
    /// <param name="graceSeconds">New delay before release from 1 to 86400 seconds.</param>
    /// <param name="blockSeconds">New reactive cooldown after release from 0 to 86400 seconds.</param>
    /// <returns>The rotated policy ID for subsequent <see cref="ReschedulePolicy"/> or <see cref="CancelPolicy"/> calls.</returns>
    /// <exception cref="HotspotException">Invalid duration, stale session, stale or missing pending policy, or closed controller.</exception>
    public Guid ReschedulePolicy(Guid sessionId, Guid policyId, int graceSeconds, int blockSeconds = 0) =>
        SetSchedule(sessionId, policyId, graceSeconds, blockSeconds);

    private Guid SetSchedule(Guid sessionId, Guid? expected, int graceSeconds, int blockSeconds)
    {
        Duration(graceSeconds);
        if (blockSeconds != 0) Duration(blockSeconds);
        Tick();
        lock (gate)
        {
            var p = Session(sessionId);
            var now = clock();
            if (expected == null && p.ReleaseAt != null)
                throw new HotspotException("scheduled", "Use reschedule with the current policy ID.");
            if (expected != null && (p.ReleaseAt is not long due || due <= now || p.PolicyId != expected))
                throw new HotspotException("stale_policy", "Policy is no longer active.");
            p.PolicyId = Guid.NewGuid();
            p.ReleaseAt = now + graceSeconds * 1000L;
            p.Duration = blockSeconds;
            Changed();
            Arm();
            return p.PolicyId.Value;
        }
    }

    /// <summary>Clear a block or cancel a pending release by the publisher-local device ID.</summary>
    /// <param name="deviceId">Device whose current policy to clear unconditionally. For delayed actions use <see cref="CancelPolicy"/>.</param>
    /// <exception cref="HotspotException">The device is unknown or the controller has closed.</exception>
    public void Unblock(Guid deviceId) => ClearPolicy(deviceId, null);

    /// <summary>Cancel only the specified active policy. An expired or replaced policy raises stale_policy.</summary>
    /// <param name="deviceId">Device ID from the same publisher, even if the device has since left.</param>
    /// <param name="policyId">Value returned by <see cref="BlockPolicy"/>, <see cref="SchedulePolicy"/> or <see cref="ReschedulePolicy"/>.</param>
    /// <exception cref="HotspotException">The policy is stale, the device is unknown or the controller has closed.</exception>
    public void CancelPolicy(Guid deviceId, Guid policyId) => ClearPolicy(deviceId, policyId);

    private void ClearPolicy(Guid deviceId, Guid? expected)
    {
        Tick();
        lock (gate)
        {
            Check();
            var p = peers.Values.FirstOrDefault(p => p.Id == deviceId)
                ?? throw new HotspotException("unknown_device", "Device is unknown in this run.");
            if (expected.HasValue && (p.PolicyId != expected || (p.ReleaseAt == null && !(p.BlockUntil > clock()))))
                throw new HotspotException("stale_policy", "Policy is no longer active.");
            p.PolicyId = null;
            p.ReleaseAt = null;
            p.BlockUntil = null;
            p.UnblockGeneration++;
            Changed();
            Arm();
        }
    }

    internal void Tick()
    {
        List<(Peer, ILink)>? expired = null;
        lock (gate)
        {
            if (stopped) return;
            var now = clock();
            bool anyChanged = false;
            foreach (var p in peers.Values)
            {
                if (p.ReleaseAt is long due && due <= now)
                {
                    p.ReleaseAt = null;
                    var until = due + p.Duration * 1000L;
                    p.BlockUntil = until > now ? until : null;
                    if (p.BlockUntil == null) p.PolicyId = null;
                    p.Generation++;
                    if (Detach(p) is { } link) (expired ??= []).Add((p, link));
                    else anyChanged = true;
                }
                else if (p.BlockUntil <= now)
                {
                    p.BlockUntil = null;
                    p.PolicyId = null;
                    anyChanged = true;
                }
            }
            if (anyChanged) Changed();
            if (expired != null || anyChanged) Arm();
        }
        if (expired != null) CloseAll(expired);
    }

    private void CloseAll(IEnumerable<(Peer Peer, ILink Link)> links)
    {
        foreach (var (peer, link) in links)
        {
            if (timer == null) CloseDetached(peer, link);
            else _ = Task.Run(() => CloseDetached(peer, link)); // Counted at detach, covered by Drained.
        }
    }

    // Observations belong to one caller. A slow read can never publish an old address into another lookup.
    private readonly record struct Endpoint(Guid Session, ILink Link, string? Address, string? Local);

    private (string? Address, string? Local) Read(ILink link)
    {
        lock (gate)
        {
            if (stopped) return default;
            nativeWork++;
        }
        try
        {
            var pair = link.ReadEndpoints();
            return link.Connected ? pair : default;
        }
        catch { return default; } // A departure may concurrently dispose the native handle.
        finally { lock (gate) { nativeWork--; CheckDrain(); } }
    }

    private (long Version, Endpoint[] Endpoints) Observe()
    {
        Endpoint[] current;
        long version;
        lock (gate)
        {
            version = membership;
            current = peers.Values.Where(p => p.Link != null)
                .Select(p => new Endpoint(p.Session!.Value, p.Link!, null, null)).ToArray();
        }
        for (int i = 0; i < current.Length; i++)
        {
            var pair = Read(current[i].Link);
            current[i] = current[i] with { Address = pair.Address, Local = pair.Local };
        }
        return (version, current);
    }

    private static ManagedClient ToClient(Peer p, string? address, long now)
    {
        int Remaining(long? at) => (int)(Math.Max(0, (at ?? 0) - now + 999) / 1000);
        return new(p.Id, p.Session, address, Remaining(p.ReleaseAt),
            Remaining(p.BlockUntil), p.Retries)
        {
            MacAddress = p.Link?.MacAddress,
            PolicyId = p.ReleaseAt != null || p.BlockUntil > now ? p.PolicyId : null
        };
    }

    /// <summary>Refresh addresses and report current connections, pending policies and close errors.</summary>
    /// <returns>A point-in-time snapshot. Use its revision with <see cref="WaitForChangeAsync"/>.</returns>
    /// <remarks>Processes due releases and can synchronously read native endpoints. Run off the UI thread.</remarks>
    public ManagedStatus Status()
    {
        Tick();
        var snapshot = Observe();
        var addresses = snapshot.Endpoints.ToDictionary(e => e.Session, e => e.Address);
        var locals = snapshot.Endpoints.Select(e => e.Local).OfType<string>().Distinct().ToArray();
        var host = locals is [var local] ? local : null;
        var scan = Volatile.Read(ref stopped) ? null : interfaces?.Read();
        Tick();
        lock (gate)
        {
            var now = clock();
            var devices = peers.Values.Where(p => p.Link != null || p.ReleaseAt != null || p.BlockUntil > now)
                .Select(p => ToClient(p, p.Session is Guid id ? addresses.GetValueOrDefault(id) : null, now)).ToArray();
            ManagedApInterface? ap = null;
            if (!stopped && scan.HasValue)
            {
                if (snapshot.Version == membership) (host, ap) = interfaces!.Resolve(scan.Value, locals);
                else ap = new("unknown");
            }
            return new(stopped ? "closed" : "running", limit, Count, devices, errors, closeErrors,
                stopped || snapshot.Version != membership ? null : host) { Revision = revision, ApInterface = ap };
        }
    }

    internal void Stop() => BeginStop()();

    // Mark closed synchronously. The owner can then run the potentially blocking closes independently.
    internal Action BeginStop()
    {
        (Peer, ILink)[] links;
        lock (gate)
        {
            stopped = true;
            Changed();
            links = peers.Values.Where(p => p.Link != null).Select(p => (p, Detach(p)!)).ToArray();
            peers.Clear();
            timer?.Dispose();
            CheckDrain();
        }
        return () => CloseAll(links);
    }
}
