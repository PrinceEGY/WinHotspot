using System.Net;

namespace WinHotspot.Tests;

public class PeerControllerTests
{
    private sealed class Link(string? address) : ILink
    {
        internal Func<bool>? Probe;
        private bool connected = true;
        public bool Connected { get => Probe?.Invoke() ?? connected; set => connected = value; }
        public string? MacAddress { get; set; }
        public string? Address { get; set; } = address;
        public Action? Reading;
        public string? Local;
        public (string?, string?) ReadEndpoints()
        {
            var captured = Address;
            Reading?.Invoke();
            return (captured, Local);
        }
        public Action? Callback;
        public int Closed;
        public bool FailClose;
        public void Watch(Action disconnected) => Callback = disconnected;
        public void Dispose()
        {
            Closed++;
            Callback?.Invoke(); // Simulate a synchronous callback from the driver during close.
            if (FailClose) throw new InvalidOperationException();
        }
    }

    private long now;
    private PeerController New(int? limit = null) => new(limit, () => now);
    private static async Task<Link> Join(PeerController p, string device, string? address = "192.0.2.2")
    {
        var link = new Link(address);
        await p.ConnectAsync(device, () => Task.FromResult<ILink>(link));
        return link;
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    [InlineData(null, 3)]
    public async Task CapacityAndCleanup(int? limit, int expected)
    {
        var p = New(limit);
        var links = new[] { await Join(p, "a"), await Join(p, "b"), await Join(p, "c") };
        Assert.Equal(expected, p.Status().ClientCount);
        Assert.Equal(3 - expected, links.Sum(l => l.Closed));
        p.SetLimit(1);
        Assert.Equal(expected, p.Status().ClientCount);
        p.Stop();
        p.Stop();
        Assert.All(links, link => Assert.Equal(1, link.Closed));
        Assert.Throws<HotspotException>(() => p.SetLimit(2));
    }

    [Fact]
    public async Task DuplicateAndDelayedDepartureDoNotCloseNewConnection()
    {
        var p = New();
        var a = await Join(p, "a");
        var session = p.Lookup("192.0.2.2");
        var acquired = false;
        await p.ConnectAsync("a", () => { acquired = true; throw new Exception(); });
        Assert.False(acquired);
        p.Disconnect(session);
        var second = await Join(p, "a");
        a.Callback!();
        Assert.NotEqual(session, p.Lookup("192.0.2.2"));
        Assert.Throws<HotspotException>(() => p.Block(session, 1));
        Assert.Equal(0, second.Closed);
    }

    [Fact]
    public async Task GraceSurvivesDepartureAndAddressReuse()
    {
        var p = New(2);
        var a = await Join(p, "a");
        var session = p.Lookup("192.0.2.2");
        p.Schedule(session, 5, 10);
        a.Callback!();
        var b = await Join(p, "b");
        var current = p.Lookup("192.0.2.2");
        Assert.Throws<HotspotException>(() => p.Disconnect(session));
        var rejoined = await Join(p, "a", "192.0.2.3");
        now = 5000;
        p.Tick();
        Assert.Equal(1, rejoined.Closed);
        Assert.Equal(0, b.Closed);
        Assert.Equal(current, p.Lookup("192.0.2.2"));
        for (int i = 0; i < 3; i++)
        {
            var retry = await Join(p, "a");
            Assert.Equal(1, retry.Closed);
            Assert.Null(retry.Callback);
        }
        Assert.Contains(p.Status().Devices, d => d.BlockSeconds == 10 && d.RetryCloses == 3);
        now = 15000;
        Assert.Equal(0, (await Join(p, "a", null)).Closed);
        Assert.Equal(2, p.Status().ClientCount);
    }

    [Fact]
    public async Task AmbiguousLookupAndExplicitCancellation()
    {
        var p = New();
        await Join(p, "a");
        var a = Assert.Single(p.Status().Devices);
        var b = await Join(p, "b");
        Assert.Throws<HotspotException>(() => p.Lookup("192.0.2.2"));
        p.Schedule(a.SessionId!.Value, 2);
        p.Unblock(a.DeviceId);
        now = 3000;
        Assert.Equal(2, p.Status().ClientCount);
        p.Block(a.SessionId.Value, 60);
        p.Unblock(a.DeviceId);
        Assert.Equal(0, (await Join(p, "a")).Closed);
        Assert.Equal(0, b.Closed);
    }

    [Fact]
    public async Task PendingRetryCannotBecomeAllowedByExpiry()
    {
        var p = New();
        await Join(p, "a");
        p.Block(p.Lookup("192.0.2.2"), 1);
        var source = new TaskCompletionSource<ILink>();
        var retry = p.ConnectAsync("a", () => source.Task);
        now = 2000;
        var late = new Link(null);
        source.SetResult(late);
        await retry;
        Assert.Equal(1, late.Closed);
        Assert.Empty(p.Status().Devices);
    }

    [Fact]
    public async Task LateArrivalCannotStealSlotOrSurviveStop()
    {
        var p = New(1);
        var source = new TaskCompletionSource<ILink>();
        var task = p.ConnectAsync("a", () => source.Task);
        var b = await Join(p, "b");
        var late = new Link(null);
        source.SetResult(late);
        await task;
        Assert.Equal(1, late.Closed);
        Assert.Equal(0, b.Closed);
        var pending = new TaskCompletionSource<ILink>();
        var task2 = p.ConnectAsync("c", () => pending.Task);
        p.Stop();
        var afterStop = new Link(null);
        pending.SetResult(afterStop);
        await task2;
        Assert.Equal(1, afterStop.Closed);
        Assert.Equal(1, b.Closed);
    }

    [Fact]
    public async Task FailedAcquisitionAndFailedCloseAreCounted()
    {
        var p = New();
        await p.ConnectAsync("a", () => throw new InvalidOperationException());
        var link = await Join(p, "a");
        link.FailClose = true;
        p.Disconnect(p.Lookup("192.0.2.2"));
        Assert.Equal(1, p.Status().ConnectionErrors);
        Assert.Equal(1, p.Status().CloseErrors);
    }

    [Fact]
    public async Task DelayedAssignmentAndReassignment()
    {
        var p = New();
        var a = await Join(p, "a", null);
        var sid = Assert.Single(p.Status().Devices).SessionId;
        a.Address = "192.0.2.5";
        Assert.Equal(sid, p.Lookup(a.Address));
        a.Address = "192.0.2.7";
        Assert.Throws<HotspotException>(() => p.Lookup("192.0.2.5"));
        Assert.Equal(sid, p.Lookup(a.Address));
    }

    [Fact]
    public async Task ClockJumpDoesNotResurrectAnExpiredBlock()
    {
        var p = New();
        var a = await Join(p, "a");
        var sid = p.Lookup("192.0.2.2");
        p.Schedule(sid, 5, 10);
        Assert.Equal("scheduled", Assert.Throws<HotspotException>(() => p.Schedule(sid, 2)).Code);
        now = 20000;
        Assert.Empty(p.Status().Devices);
        Assert.Equal(1, a.Closed);
        Assert.Equal(0, (await Join(p, "a")).Closed);
    }

    [Fact]
    public async Task GraceOnlyInvalidatesAnInFlightAcquire()
    {
        var p = New();
        var a = await Join(p, "a");
        p.Schedule(p.Lookup("192.0.2.2"), 1);
        a.Callback!();
        var source = new TaskCompletionSource<ILink>();
        var request = p.ConnectAsync("a", () => source.Task);
        now = 1500;
        var late = new Link(null);
        source.SetResult(late);
        await request;
        Assert.Equal(1, late.Closed);
        Assert.Equal(0, (await Join(p, "a")).Closed);
    }

    [Fact]
    public async Task EveryConcurrentBlockedRetryIsClosed()
    {
        var p = New();
        await Join(p, "a");
        p.Block(p.Lookup("192.0.2.2"), 3);
        var first = new TaskCompletionSource<ILink>();
        var request = p.ConnectAsync("a", () => first.Task);
        var retries = Enumerable.Range(0, 4).Select(_ => Join(p, "a")).ToArray();
        first.SetResult(new Link(null));
        await request;
        Assert.All(await Task.WhenAll(retries), link => Assert.Equal(1, link.Closed));
        Assert.Equal(5, Assert.Single(p.Status().Devices).RetryCloses);
    }

    [Fact]
    public async Task InvalidPoliciesAndDisconnectedHandles()
    {
        var p = New();
        var link = new Link(null) { Connected = false };
        await p.ConnectAsync("a", () => Task.FromResult<ILink>(link));
        Assert.Equal(1, link.Closed);
        Assert.Empty(p.Status().Devices);
        Assert.Equal("unknown_device", Assert.Throws<HotspotException>(() => p.Unblock(Guid.NewGuid())).Code);
        Assert.Equal("invalid_argument", Assert.Throws<HotspotException>(() => p.Lookup("invalid")).Code);
        foreach (var seconds in new[] { 0, -1, 86401 })
            Assert.Equal("invalid_argument", Assert.Throws<HotspotException>(() => p.Block(Guid.Empty, seconds)).Code);
    }

    [Fact]
    public async Task ValidateBeforeAccessingWindows()
    {
        Guard.Secret("fixture-123");
        Assert.Throws<HotspotException>(() => Guard.Ssid("\uD800"));
        Assert.Throws<HotspotException>(() => Guard.Ssid(new string('ع', 17)));
        Assert.Throws<HotspotException>(() => Guard.Secret("test\rtest"));
        Assert.Throws<HotspotException>(() => New(0));
        using (Guard.Acquire())
        {
            Assert.Equal("invalid_argument", (await Assert.ThrowsAsync<HotspotException>(() =>
                ManagedHotspot.StartAsync("fixture", "fixture-123", 0))).Code);
            Assert.Equal("invalid_argument", (await Assert.ThrowsAsync<HotspotException>(() =>
                ManagedHotspot.StartAsync("fixture", "short"))).Code);
            Assert.Equal("busy", (await Assert.ThrowsAsync<HotspotException>(() =>
                ManagedHotspot.StartAsync("fixture", "fixture-123"))).Code);
        }
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ManagedHotspot.StartAsync("fixture", "fixture-123", cancellationToken: cancelled.Token));
    }

    [Fact]
    public void OnlyOneOwnerAtATime()
    {
        using (Guard.Acquire())
            Assert.Equal("busy", Assert.Throws<HotspotException>(() => Guard.Acquire()).Code);
        using var next = Guard.Acquire();
    }

    [Fact]
    public async Task ConcurrentStatusCannotRevertALookup()
    {
        var p = New();
        var a = await Join(p, "a");
        var b = await Join(p, "b", "192.0.2.3");
        using var paused = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        a.Reading = () =>
        {
            a.Reading = null;
            paused.Set();
            resume.Wait(TimeSpan.FromSeconds(5));
        };
        var old = Task.Run(p.Status);
        Assert.True(paused.Wait(TimeSpan.FromSeconds(5)));
        a.Address = "192.0.2.4";
        b.Address = null;
        b.Reading = () => { b.Reading = null; resume.Set(); old.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult(); };
        Assert.Equal("no_unique_client", Assert.Throws<HotspotException>(() => p.Lookup("192.0.2.2")).Code);
        await old;
    }

    [Fact]
    public async Task MacAddressOnlyFollowsTheCurrentLink()
    {
        var p = New();
        var first = await Join(p, "a");
        first.MacAddress = "02:10:20:30:40:AB";
        var client = p.LookupClient(first.Address!);
        Assert.Equal(first.MacAddress, client.MacAddress);
        Assert.Equal(client, Assert.Single(p.Status().Devices));
        p.Schedule(client.SessionId!.Value, 10);
        first.Callback!();
        Assert.Null(Assert.Single(p.Status().Devices).MacAddress);
        await Join(p, "a");
        Assert.Null(p.LookupClient(first.Address!).MacAddress);
    }

    [Fact]
    public async Task LookupValidatesAddressAndRechecksCandidate()
    {
        var p = New();
        var a = await Join(p, "a", "192.0.2.8");
        Assert.Equal(p.Lookup(a.Address!), p.Lookup("::ffff:192.0.2.8"));
        foreach (var bad in new[] { "192.0.2.010", "192.0.520", "0xc0000208", "::1" })
            Assert.Equal("invalid_argument", Assert.Throws<HotspotException>(() => p.Lookup(bad)).Code);
        a.Local = "192.0.2.1";
        Assert.Equal(a.Local, p.Status().HostAddress);
        a.Reading = () => a.Address = "192.0.2.9";
        Assert.Throws<HotspotException>(() => p.Lookup("192.0.2.8"));
        a.Connected = false;
        Assert.Throws<HotspotException>(() => p.Lookup("192.0.2.9"));
        a.Callback!();
        Assert.Null(p.Status().HostAddress);
        Assert.Null(DirectLink.IPv4("169.254.4.5"));
        Assert.Null(DirectLink.IPv4("fe80::1"));
    }

    [Theory]
    [InlineData("192.0.2.2")]
    [InlineData("192.0.2.4")]
    [InlineData(null)]
    public async Task LookupRejectsChangesOnANonmatchingLink(string? nextAddress)
    {
        var p = New();
        var a = await Join(p, "a", "192.0.2.2");
        var b = await Join(p, "b", "192.0.2.3");
        var session = p.Lookup(a.Address!);
        b.Reading = () =>
        {
            b.Reading = null;
            b.Address = nextAddress; // Changed after the first read captured the old address.
        };

        Assert.Equal("no_unique_client", Assert.Throws<HotspotException>(() => p.Lookup(a.Address!)).Code);
        Assert.Equal(0, a.Closed + b.Closed);
        b.Address = "192.0.2.3";
        Assert.Equal(session, p.Lookup(a.Address!));
        p.Stop();
    }

    [Fact]
    public async Task ReconcileBeforeDelayedDeparture()
    {
        var p = New();
        var old = await Join(p, "a");
        old.Connected = false;
        var replacement = await Join(p, "a");
        old.Callback!();
        Assert.Equal(1, old.Closed);
        Assert.Equal(0, replacement.Closed);
        Assert.Equal(1, p.Status().ClientCount);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task QueuedRequestCannotCrossDeadline(int block)
    {
        var p = New();
        var old = await Join(p, "a");
        p.Schedule(p.Lookup(old.Address!), 1, block);
        old.Callback!();
        var source = new TaskCompletionSource<ILink>();
        var first = p.ConnectAsync("a", () => source.Task);
        bool acquired = false;
        var queued = p.ConnectAsync("a", () => { acquired = true; return Task.FromResult<ILink>(new Link(null)); });
        now = 3000;
        source.SetResult(new Link(null));
        await Task.WhenAll(first, queued);
        Assert.False(acquired);
        Assert.Empty(p.Status().Devices);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExplicitUnblockSupersedesQueuedRejections(bool conditional)
    {
        var p = New();
        await Join(p, "a");
        var a = Assert.Single(p.Status().Devices);
        var policy = p.BlockPolicy(a.SessionId!.Value, 120);
        var first = new TaskCompletionSource<ILink>();
        var request = p.ConnectAsync("a", () => first.Task);
        bool acquired = false;
        var queued = p.ConnectAsync("a", () => { acquired = true; return Task.FromResult<ILink>(new Link(null)); });
        if (conditional) p.CancelPolicy(a.DeviceId, policy);
        else p.Unblock(a.DeviceId);
        var link = new Link(null);
        first.SetResult(link);
        await Task.WhenAll(request, queued);
        Assert.False(acquired);
        Assert.Equal(0, link.Closed);
        Assert.Equal(1, p.Status().ClientCount);
    }

    [Fact]
    public async Task ChurnPreservesPoliciesAndBoundsIdleHistory()
    {
        var p = New();
        await Join(p, "a");
        p.Block(p.Lookup("192.0.2.2"), 60);
        var idle = await Join(p, "idle");
        var original = p.Status().Devices.Single(d => d.SessionId.HasValue).DeviceId;
        idle.Callback!();
        for (int i = 0; i < 2000; i++)
        {
            now++;
            (await Join(p, i.ToString())).Callback!();
        }
        await Join(p, "idle");
        Assert.Equal(original, p.Status().Devices.Single(d => d.SessionId.HasValue).DeviceId);
        Assert.InRange(p.RetainedCount, 1, 256);
        Assert.Equal(1, (await Join(p, "a")).Closed);
    }

    [Fact]
    public async Task ConditionalCancellationProtectsReplacementPolicy()
    {
        var p = New();
        await Join(p, "a");
        var a = Assert.Single(p.Status().Devices);
        var schedule = p.SchedulePolicy(a.SessionId!.Value, 1, 10);
        now = 2000;
        Assert.Equal(schedule, Assert.Single(p.Status().Devices).PolicyId);
        p.CancelPolicy(a.DeviceId, schedule);
        await Join(p, "a");
        var block = p.BlockPolicy(p.Lookup("192.0.2.2"), 60);
        Assert.Equal("stale_policy", Assert.Throws<HotspotException>(() => p.CancelPolicy(a.DeviceId, schedule)).Code);
        Assert.Equal(block, Assert.Single(p.Status().Devices).PolicyId);
        now += 60000;
        Assert.Equal("stale_policy", Assert.Throws<HotspotException>(() => p.CancelPolicy(a.DeviceId, block)).Code);
    }

    [Fact]
    public async Task DepartureDuringConnectionProbeDoesNotLoseReplacement()
    {
        var p = New();
        var old = await Join(p, "a");
        old.Probe = () => { old.Callback!(); throw new ObjectDisposedException("old"); };
        var replacement = await Join(p, "a");
        Assert.Equal(0, p.Status().ConnectionErrors);
        Assert.Equal(1, p.Status().ClientCount);
        Assert.Equal(0, replacement.Closed);
        Assert.Equal(1, old.Closed);
    }

    [Fact]
    public async Task WaitForChangeDoesNotMissRacesOrRunConsumersUnderTheLock()
    {
        var p = New();
        var before = p.Status().Revision;
        var waiter = p.WaitForChangeAsync(before);
        Assert.False(waiter.IsCompleted);
        await Join(p, "a");
        var joined = await waiter.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(joined > before);
        p.Schedule(p.Lookup("192.0.2.2"), 5);
        Assert.True(await p.WaitForChangeAsync(joined) > joined);
        var stopped = p.WaitForChangeAsync(p.Status().Revision);
        p.Stop();
        await stopped.WaitAsync(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task SimultaneousArrivalsRespectFinalSlot()
    {
        var p = New(1);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var links = new[] { new Link("192.0.2.1"), new Link("192.0.2.2") };
        var requests = links.Select((link, i) => p.ConnectAsync(i.ToString(), async () =>
        {
            await release.Task;
            return link;
        })).ToArray();
        release.SetResult();
        await Task.WhenAll(requests);
        Assert.Equal(1, p.Status().ClientCount);
        Assert.Equal(1, links.Sum(l => l.Closed));
        p.Stop();
        Assert.All(links, link => Assert.Equal(1, link.Closed));
    }

    [Theory]
    [InlineData(123, 1)]
    [InlineData(456, 2)]
    [InlineData(789, null)]
    public async Task SeededChurnPreservesOwnership(int seed, int? limit)
    {
        var p = New(limit);
        var random = new Random(seed);
        var owned = new List<Link>();
        var stale = new List<Guid>();
        for (int i = 0; i < 600; i++)
        {
            now += random.Next(1000);
            var snapshot = p.Status();
            var active = snapshot.Devices.Where(d => d.SessionId.HasValue).ToArray();
            Assert.Equal(active.Length, snapshot.ClientCount);
            Assert.Equal(active.Length, active.Select(d => d.SessionId).Distinct().Count());
            Assert.True(active.Length <= (limit ?? 12));
            if (stale.Count > 0)
                Assert.Throws<HotspotException>(() => p.Disconnect(stale[random.Next(stale.Count)]));
            if (active.Length == 0 || random.Next(2) == 0)
            {
                var n = random.Next(12);
                await p.ConnectAsync(n.ToString(), () =>
                {
                    var link = new Link($"192.0.2.{n + 1}");
                    owned.Add(link);
                    return Task.FromResult<ILink>(link);
                });
                continue;
            }
            var current = active[random.Next(active.Length)];
            var id = current.SessionId!.Value;
            if (current.PolicyId.HasValue) p.CancelPolicy(current.DeviceId, current.PolicyId.Value);
            else if (random.Next(2) == 0) p.Schedule(id, 2, 2);
            else
            {
                if (random.Next(2) == 0) p.Disconnect(id);
                else p.Block(id, 3);
                stale.Add(id);
            }
        }
        p.Stop();
        Assert.All(owned, link => Assert.Equal(1, link.Closed));
    }

    [Fact]
    public async Task ReschedulePolicyRotatesPolicyAndPreservesTimerOnError()
    {
        var p = New();
        var a = await Join(p, "a", "192.0.2.2");
        var b = await Join(p, "b", "192.0.2.3");
        var clientA = p.LookupClient("192.0.2.2");
        var sidA = clientA.SessionId!.Value;
        var sidB = p.Lookup("192.0.2.3");

        var p1 = p.SchedulePolicy(sidA, 10, 30);
        Assert.Equal("scheduled", Assert.Throws<HotspotException>(() => p.Schedule(sidA, 5)).Code);
        Assert.Equal("scheduled", Assert.Throws<HotspotException>(() => p.SchedulePolicy(sidA, 5, 10)).Code);

        foreach (var bad in new[] { (0, 0), (-1, 0), (86401, 0), (5, -1), (5, 86401) })
            Assert.Equal("invalid_argument", Assert.Throws<HotspotException>(() => p.ReschedulePolicy(sidA, p1, bad.Item1, bad.Item2)).Code);
        Assert.Equal("stale_policy", Assert.Throws<HotspotException>(() => p.ReschedulePolicy(sidA, Guid.NewGuid(), 5)).Code);
        Assert.Equal("stale_session", Assert.Throws<HotspotException>(() => p.ReschedulePolicy(Guid.NewGuid(), p1, 5)).Code);
        Assert.Equal("stale_policy", Assert.Throws<HotspotException>(() => p.ReschedulePolicy(sidB, Guid.NewGuid(), 5)).Code);

        var unchanged = p.LookupClient("192.0.2.2");
        Assert.Equal(p1, unchanged.PolicyId);
        Assert.Equal(10, unchanged.GraceSeconds);

        var p2 = p.ReschedulePolicy(sidA, p1, 3, 5);
        Assert.NotEqual(p1, p2);
        var updated = p.LookupClient("192.0.2.2");
        Assert.Equal(p2, updated.PolicyId);
        Assert.Equal(3, updated.GraceSeconds);
        Assert.Equal(0, updated.BlockSeconds);
        Assert.Equal("stale_policy", Assert.Throws<HotspotException>(() => p.ReschedulePolicy(sidA, p1, 5)).Code);
        Assert.Equal("stale_policy", Assert.Throws<HotspotException>(() => p.CancelPolicy(clientA.DeviceId, p1)).Code);
        Assert.Equal("scheduled", Assert.Throws<HotspotException>(() => p.Schedule(sidA, 5)).Code);

        now = 3000;
        p.Tick();
        Assert.Equal(1, a.Closed);
        Assert.Equal(0, b.Closed);
        Assert.Equal("stale_session", Assert.Throws<HotspotException>(() => p.ReschedulePolicy(sidA, p2, 10)).Code);
        var cooling = p.Status().Devices.Single(d => d.DeviceId == clientA.DeviceId);
        Assert.Equal(p2, cooling.PolicyId);
        Assert.Equal(5, cooling.BlockSeconds);

        now = 8000;
        var a2 = await Join(p, "a", "192.0.2.2");
        var sidA2 = p.Lookup("192.0.2.2");
        var p3 = p.SchedulePolicy(sidA2, 10, 20);
        // Reschedule across departure and rejoin requires the new session ID.
        a2.Callback!();
        var a3 = await Join(p, "a", "192.0.2.2");
        var sidA3 = p.Lookup("192.0.2.2");
        Assert.NotEqual(sidA2, sidA3);
        Assert.Equal("stale_session", Assert.Throws<HotspotException>(() => p.ReschedulePolicy(sidA2, p3, 2)).Code);
        Assert.Equal(p3, p.LookupClient("192.0.2.2").PolicyId);

        var p4 = p.ReschedulePolicy(sidA3, p3, 2);
        Assert.NotEqual(p3, p4);
        now = 10000;
        p.Tick();
        Assert.Equal(1, a3.Closed);
        Assert.DoesNotContain(p.Status().Devices, d => d.DeviceId == clientA.DeviceId);
        Assert.Equal(0, (await Join(p, "a", "192.0.2.2")).Closed);
    }

    [Fact]
    public async Task LookupClientReturnsManagedClientAndPreservesLookup()
    {
        var p = New();
        await Join(p, "a", "192.0.2.8");
        var expected = Assert.Single(p.Status().Devices);
        var fromString = p.LookupClient("192.0.2.8");
        var fromMapped = p.LookupClient("::ffff:192.0.2.8");
        var fromIp = p.LookupClient(IPAddress.Parse("192.0.2.8"));
        var fromMappedIp = p.LookupClient(IPAddress.Parse("192.0.2.8").MapToIPv6());

        Assert.Equal(expected, fromString);
        Assert.Equal(expected, fromMapped);
        Assert.Equal(expected, fromIp);
        Assert.Equal(expected, fromMappedIp);
        Assert.Equal("192.0.2.8", fromMapped.Address);
        Assert.Equal(expected.SessionId!.Value, p.Lookup("192.0.2.8"));
        Assert.Equal(expected.SessionId.Value, p.Lookup(IPAddress.Parse("192.0.2.8")));

        var policy = p.SchedulePolicy(expected.SessionId.Value, 5, 10);
        var scheduled = p.LookupClient("192.0.2.8");
        Assert.Equal(expected.DeviceId, scheduled.DeviceId);
        Assert.Equal(policy, scheduled.PolicyId);
        Assert.Equal(5, scheduled.GraceSeconds);
        Assert.Equal(0, scheduled.BlockSeconds);

        now = 5000;
        p.Tick();
        Assert.Equal(1, (await Join(p, "a", "192.0.2.8")).Closed);
        now = 15000;
        await Join(p, "a", "192.0.2.8");
        var rejoined = p.LookupClient("192.0.2.8");
        Assert.Equal(expected.DeviceId, rejoined.DeviceId);
        Assert.NotEqual(expected.SessionId, rejoined.SessionId);
        Assert.Null(rejoined.PolicyId);
        Assert.Equal(1, rejoined.RetryCloses);

        Assert.Throws<ArgumentNullException>(() => p.LookupClient((IPAddress)null!));
        Assert.Equal("invalid_argument", Assert.Throws<HotspotException>(() => p.LookupClient("192.0.2.010")).Code);
        await Join(p, "b", "192.0.2.8");
        Assert.Equal("no_unique_client", Assert.Throws<HotspotException>(() => p.LookupClient("192.0.2.8")).Code);
        p.Stop();
        Assert.Equal("closed", Assert.Throws<HotspotException>(() => p.LookupClient("192.0.2.8")).Code);
    }

    [Fact]
    public async Task TimeoutRefreshProcessesDuePoliciesBeforeReportingNoChange()
    {
        var p = New();
        var link = await Join(p, "a");
        p.Schedule(p.Lookup(link.Address!), 1, 2);
        var revision = p.Status().Revision;
        var waiting = p.WaitForChangeAsync(revision);
        now = 999;
        Assert.Equal(revision, p.RefreshRevision());
        Assert.False(waiting.IsCompleted);
        now = 1000;
        var released = p.RefreshRevision();
        Assert.True(released > revision);
        Assert.Equal(released, await waiting.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal(1, link.Closed);
        now = 3000;
        var expired = p.RefreshRevision();
        Assert.True(expired > released);
        Assert.Equal(expired, p.RefreshRevision());
    }

    [Fact]
    public async Task CooldownExpiryAdvancesRevisionAndPreservesPendingRejection()
    {
        var p = New();
        await Join(p, "a");
        p.Block(p.Lookup("192.0.2.2"), 5);
        var blockedRev = p.Status().Revision;
        now = 4999;
        p.Tick();
        Assert.Equal(blockedRev, p.Status().Revision);

        var waiter = p.WaitForChangeAsync(blockedRev);
        Assert.False(waiter.IsCompleted);
        now = 5000;
        p.Tick();
        var expiredRev = await waiter.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(expiredRev > blockedRev);
        Assert.Empty(p.Status().Devices);
        now = 6000;
        p.Tick();
        Assert.Equal(expiredRev, p.Status().Revision);

        // Schedule -> cooldown -> natural expiry via WaitForChangeAsync.
        await Join(p, "a");
        p.SchedulePolicy(p.Lookup("192.0.2.2"), 2, 3);
        now = 8000;
        p.Tick();
        var coolingRev = p.Status().Revision;
        Assert.Equal(3, Assert.Single(p.Status().Devices).BlockSeconds);
        now = 11000;
        var afterCooldownRev = await p.WaitForChangeAsync(coolingRev).WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(afterCooldownRev > coolingRev);
        Assert.Empty(p.Status().Devices);

        // Natural expiry observed before acquire finishes must still reject the pending retry.
        await Join(p, "a");
        p.Block(p.Lookup("192.0.2.2"), 1);
        var revBeforeExpiry = p.Status().Revision;
        var source = new TaskCompletionSource<ILink>();
        var retry = p.ConnectAsync("a", () => source.Task);
        now = 12000;
        var revAfterExpiry = await p.WaitForChangeAsync(revBeforeExpiry).WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(revAfterExpiry > revBeforeExpiry);
        Assert.Empty(p.Status().Devices);
        var late = new Link(null);
        source.SetResult(late);
        await retry;
        Assert.Equal(1, late.Closed);
        Assert.Empty(p.Status().Devices);
        Assert.Equal(0, (await Join(p, "a")).Closed);

        Assert.Equal(p.Status().Revision, await p.WaitForChangeAsync(-1));
    }

    [Fact]
    public async Task DiffingSessionIdsDetectsNewJoinsAcrossRejoinAndSwap()
    {
        var p = New();
        var initial = p.Status();
        var seen = new HashSet<Guid>();
        var rev = initial.Revision;

        var first = await Join(p, "a", "192.0.2.2");
        rev = await p.WaitForChangeAsync(rev).WaitAsync(TimeSpan.FromSeconds(2));
        var snap1 = p.Status();
        var current1 = snap1.Devices.Where(d => d.SessionId.HasValue).Select(d => d.SessionId!.Value).ToHashSet();
        var joined1 = current1.Except(seen).ToArray();
        var sid1 = Assert.Single(joined1);
        seen = current1;

        // Same device departs and rejoins before the next poll: ClientCount stays 1 and DeviceId is unchanged.
        first.Callback!();
        var second = await Join(p, "a", "192.0.2.2");
        rev = await p.WaitForChangeAsync(rev).WaitAsync(TimeSpan.FromSeconds(2));
        var snap2 = p.Status();
        Assert.Equal(1, snap2.ClientCount);
        var current2 = snap2.Devices.Where(d => d.SessionId.HasValue).Select(d => d.SessionId!.Value).ToHashSet();
        var sid2 = Assert.Single(current2.Except(seen));
        Assert.NotEqual(sid1, sid2);
        Assert.Equal(sid1, Assert.Single(seen.Except(current2)));
        seen = current2;

        // One device leaves and a different device joins before the next poll.
        second.Callback!();
        await Join(p, "b", "192.0.2.3");
        rev = await p.WaitForChangeAsync(rev).WaitAsync(TimeSpan.FromSeconds(2));
        var snap3 = p.Status();
        Assert.Equal(1, snap3.ClientCount);
        var current3 = snap3.Devices.Where(d => d.SessionId.HasValue).Select(d => d.SessionId!.Value).ToHashSet();
        var sid3 = Assert.Single(current3.Except(seen));
        Assert.NotEqual(sid2, sid3);
        Assert.Equal(sid2, Assert.Single(seen.Except(current3)));
    }
}
