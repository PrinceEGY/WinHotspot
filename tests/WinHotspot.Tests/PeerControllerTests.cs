namespace WinHotspot.Tests;

public class PeerControllerTests
{
    private sealed class Link(string? address) : ILink
    {
        public bool Connected { get; set; } = true;
        public string? Address { get; set; } = address;
        public (string?, string?) ReadEndpoints() => (Address, null);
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
}
