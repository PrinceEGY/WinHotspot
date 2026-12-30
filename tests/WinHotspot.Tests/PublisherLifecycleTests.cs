using State = Windows.Devices.WiFiDirect.WiFiDirectAdvertisementPublisherStatus;

namespace WinHotspot.Tests;

public class PublisherLifecycleTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(5);
    private sealed class Lease : IDisposable
    {
        internal readonly TaskCompletionSource Released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Dispose() => Released.TrySetResult();
    }

    private sealed class Backend : IPublisherBackend
    {
        internal readonly Lease Lease = new();
        internal Action? DuringStart;
        internal Action<string> Ended = null!;
        internal Func<Func<IIncomingRequest>, Task> Requested = null!;
        internal readonly TaskCompletionSource StopCalled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool Disposed, FailStop;

        public void Start(string ssid, string password, Action started, Action<string> ended,
            Func<Func<IIncomingRequest>, Task> requested)
        {
            Ended = ended;
            Requested = requested;
            started();
            DuringStart?.Invoke();
        }

        public Task StopAsync()
        {
            StopCalled.TrySetResult();
            if (FailStop) throw new InvalidOperationException();
            Ended("Stopped");
            return Task.CompletedTask;
        }

        public void Dispose() => Disposed = true;
        internal Task<ManagedHotspot> StartOwner(CancellationToken token = default, int timeout = 4000) =>
            ManagedHotspot.StartCoreAsync(this, Lease, "test", "fixture-only", null, token,
                shutdownTimeout: TimeSpan.FromMilliseconds(timeout));
    }

    private sealed class Link : ILink
    {
        internal int Closes;
        internal Action? DuringClose;
        public bool Connected => true;
        public (string?, string?) ReadEndpoints() => ("192.0.2.1", null);
        public void Watch(Action disconnected) { }
        public void Dispose()
        {
            Interlocked.Increment(ref Closes);
            DuringClose?.Invoke();
        }
    }

    private sealed class Request(Task<ILink> acquire) : IIncomingRequest
    {
        public string Id => "A";
        public CancellationToken AcquisitionToken { get; private set; }
        public Task<ILink> AcquireAsync(CancellationToken token)
        {
            AcquisitionToken = token;
            return acquire; // Simulate a driver that ignores cancellation.
        }
        public bool Disposed;
        public void Dispose() => Disposed = true;
    }

    [Fact]
    public async Task RunningOwnerRefreshesInterfaceIndependentlyOfPublisherEvents()
    {
        var backend = new Backend();
        var port = new DirectPort(Guid.NewGuid(), WlanRole.GroupOwner, true, [], 7, 11, "fe80::1%11");
        DirectPort[]? ports = [];
        await using var owner = await ManagedHotspot.StartCoreAsync(backend, backend.Lease, "test", "fixture-only",
            null, CancellationToken.None, new DirectInterfaces(() => ports, []));
        var clients = owner.Clients;
        Assert.Equal("pending", clients.Status().ApInterface!.State);
        ports = [port];
        var pending = clients.Status();
        Assert.Null(pending.HostAddress);
        Assert.Equal(port.Id, pending.ApInterface!.Id);
        Assert.Equal("pending", pending.ApInterface.State);
        ports = [port with { Addresses = ["192.0.2.1"], Channel = 36, FrequencyMHz = 5180 }];
        var ready = clients.Status();
        Assert.Equal("192.0.2.1", ready.HostAddress);
        Assert.Equal(new ManagedApInterface("ready", port.Id, 7, 11, "fe80::1%11", 36, "5GHz"), ready.ApInterface);
        ports = [ports[0] with { Channel = 149, FrequencyMHz = null }];
        var moved = clients.Status();
        Assert.Equal(149, moved.ApInterface!.Channel);
        Assert.Null(moved.ApInterface.Band);
        ports = null;
        Assert.Equal(new ManagedApInterface("unknown"), clients.Status().ApInterface);
        ports = [];
        var lost = clients.Status();
        Assert.Equal("running", lost.State);
        Assert.Equal(new ManagedApInterface("lost"), lost.ApInterface);
        Assert.Null(lost.HostAddress);
        Assert.Equal(ready.Revision, lost.Revision);
        await owner.DisposeAsync();
        Assert.Null(clients.Status().ApInterface);
    }

    [Fact]
    public async Task RadioFailureWakesPendingWaitAndPreservesTheTerminalReason()
    {
        var backend = new Backend();
        await using var owner = await backend.StartOwner();
        var revision = owner.Clients.Status().Revision;
        var waiting = owner.Clients.WaitForChangeAsync(revision);
        Assert.False(waiting.IsCompleted);
        backend.Ended("radio_unavailable");
        Assert.True(await waiting.WaitAsync(Deadline) > revision);
        Assert.True(owner.Clients.IsStopped);
        var failure = ManagedHotspot.PublisherFailure(await owner.Completion.WaitAsync(Deadline));
        Assert.Equal("publisher_failed", failure.Code);
        Assert.Equal("radio_unavailable", failure.Reason);
    }

    [Fact]
    public async Task RadioFailureIsDistinctFromGenericAbort()
    {
        var b = new Backend();
        b.DuringStart = () => b.Ended("radio_unavailable");
        var error = await Assert.ThrowsAsync<HotspotException>(() => b.StartOwner());
        Assert.Equal("publisher_failed", error.Code);
        Assert.Equal("radio_unavailable", error.Reason);
        Assert.True(b.Disposed);
    }

    [Fact]
    public async Task StartupFailureAndCancellationReleaseLease()
    {
        var b = new Backend { DuringStart = () => throw new InvalidOperationException() };
        await Assert.ThrowsAsync<InvalidOperationException>(() => b.StartOwner());
        Assert.True(b.Disposed && b.Lease.Released.Task.IsCompleted);
        var aborted = new Backend();
        aborted.DuringStart = () => aborted.Ended("Aborted");
        Assert.Equal("publisher_failed", (await Assert.ThrowsAsync<HotspotException>(() => aborted.StartOwner())).Code);
        using var cts = new CancellationTokenSource();
        var cancelled = new Backend { DuringStart = cts.Cancel };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled.StartOwner(cts.Token));
        Assert.True(cancelled.Disposed && cancelled.Lease.Released.Task.IsCompleted);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DetachedCloseDoesNotPreventPublisherStopOrReleaseLeaseEarly(bool scheduled)
    {
        var b = new Backend();
        await using var owner = await b.StartOwner();
        using var resume = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var link = new Link { DuringClose = () => { entered.SetResult(); resume.Wait(Deadline); } };
        await b.Requested(() => new Request(Task.FromResult<ILink>(link)));
        var session = owner.Clients.Lookup("192.0.2.1");
        var action = Task.Run(() =>
        {
            if (scheduled) owner.Clients.Schedule(session, 1);
            else owner.Clients.Disconnect(session);
        });
        try
        {
            await entered.Task.WaitAsync(Deadline);
            var stop = owner.DisposeAsync().AsTask();
            await b.StopCalled.Task.WaitAsync(Deadline);
            Assert.False(stop.IsCompleted);
            Assert.False(b.Lease.Released.Task.IsCompleted);
        }
        finally { resume.Set(); }
        await action.WaitAsync(Deadline);
        Assert.Equal("disposed", await owner.Completion.WaitAsync(Deadline));
        Assert.True(b.Lease.Released.Task.IsCompleted);
        Assert.Equal(1, link.Closes);
    }

    [Fact]
    public async Task TimedOutDrainRetainsLeaseUntilLateHandleCloses()
    {
        var b = new Backend();
        await using var owner = await b.StartOwner(timeout: 80);
        var source = new TaskCompletionSource<ILink>(TaskCreationOptions.RunContinuationsAsynchronously);
        var request = new Request(source.Task);
        var pending = b.Requested(() => request);
        await owner.DisposeAsync().AsTask().WaitAsync(Deadline);
        Assert.True((await owner.Termination).TimedOut);
        Assert.Equal("stop_failed", await owner.Completion);
        Assert.False(b.Lease.Released.Task.IsCompleted);
        var late = new Link();
        source.SetResult(late);
        await pending.WaitAsync(Deadline);
        await b.Lease.Released.Task.WaitAsync(Deadline);
        Assert.True(request.Disposed);
        Assert.Equal(1, late.Closes);
    }

    [Fact]
    public async Task AcquisitionWatchdogStopsOwnerAndRetainsLeaseThroughLateClose()
    {
        var b = new Backend();
        await using var owner = await ManagedHotspot.StartCoreAsync(b, b.Lease, "test", "fixture-only",
            null, CancellationToken.None, shutdownTimeout: TimeSpan.FromMilliseconds(80),
            acquisitionTimeout: TimeSpan.FromMilliseconds(50));
        var source = new TaskCompletionSource<ILink>(TaskCreationOptions.RunContinuationsAsynchronously);
        var request = new Request(source.Task);
        var pending = b.Requested(() => request);
        bool heldDuringClose = false;
        var late = new Link { DuringClose = () => heldDuringClose = !b.Lease.Released.Task.IsCompleted };
        try
        {
            // Only the watchdog can initiate shutdown. Allow its five-second cancellation grace.
            await b.StopCalled.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(request.AcquisitionToken.IsCancellationRequested);
            var result = await owner.Termination.WaitAsync(Deadline);
            Assert.True(result.TimedOut);
            Assert.Equal("stop_failed", result.Reason);
            Assert.Equal(result.Reason, await owner.Completion.WaitAsync(Deadline));
            Assert.False(pending.IsCompleted);
            Assert.False(request.Disposed);
            Assert.False(b.Disposed);
            Assert.False(b.Lease.Released.Task.IsCompleted);
        }
        finally { source.SetResult(late); }

        await pending.WaitAsync(Deadline);
        await b.Lease.Released.Task.WaitAsync(Deadline);
        Assert.True(heldDuringClose);
        Assert.Equal(1, late.Closes);
        Assert.True(request.Disposed);
        Assert.True(b.Disposed);
    }

    [Fact]
    public async Task UnexpectedAbortAndCleanupErrorsAreObservable()
    {
        var b = new Backend();
        await using var owner = await b.StartOwner();
        var link = new Link { DuringClose = () => throw new InvalidOperationException() };
        await b.Requested(() => new Request(Task.FromResult<ILink>(link)));
        b.Ended("Aborted");
        var result = await owner.Termination.WaitAsync(Deadline);
        Assert.Equal("Aborted", result.Reason);
        Assert.Equal(1, result.CloseErrors);
        Assert.True(b.Disposed);
        var failing = new Backend { FailStop = true };
        await using var failed = await failing.StartOwner();
        await failed.DisposeAsync();
        Assert.Equal("stop_failed", await failed.Completion);
    }

    [Fact]
    public async Task RepeatStartAndStop()
    {
        for (int i = 0; i < 100; i++)
        {
            var b = new Backend();
            await using var owner = await b.StartOwner();
            await Task.WhenAll(owner.DisposeAsync().AsTask(), owner.DisposeAsync().AsTask()).WaitAsync(Deadline);
            Assert.True(b.Disposed && b.Lease.Released.Task.IsCompleted);
        }
    }

    [Fact]
    public async Task CancelledStartupRetriesStopOnLateStarted()
    {
        var running = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var halted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var status = State.Created;
        int calls = 0;
        var stop = WindowsPublisherBackend.StopPublisherAsync(() => status, () =>
        {
            if (++calls == 1) throw new InvalidOperationException();
            halted.SetResult();
        }, running.Task, halted.Task);
        Assert.False(stop.IsCompleted);
        status = State.Started;
        running.SetResult();
        await stop.WaitAsync(Deadline);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task ConcurrentAbortAlreadyHalted()
    {
        var state = State.Started;
        var pending = new TaskCompletionSource();
        await WindowsPublisherBackend.StopPublisherAsync(() => state, () =>
        {
            state = State.Aborted;
            throw new InvalidOperationException();
        }, Task.CompletedTask, pending.Task).WaitAsync(Deadline);
    }

    [Fact]
    public async Task StalledCloseDoesNotHoldOtherClients()
    {
        var b = new Backend();
        await using var owner = await b.StartOwner();
        using var resume = new ManualResetEventSlim();
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = new Link { DuringClose = () => resume.Wait(Deadline) };
        var second = new Link { DuringClose = () => closed.SetResult() };
        await owner.Clients.ConnectAsync("a", () => Task.FromResult<ILink>(first));
        await owner.Clients.ConnectAsync("b", () => Task.FromResult<ILink>(second));
        var stop = owner.DisposeAsync().AsTask();
        try
        {
            await closed.Task.WaitAsync(Deadline);
            Assert.False(stop.IsCompleted);
        }
        finally { resume.Set(); }
        await stop.WaitAsync(Deadline);
        Assert.Equal(1, first.Closes);
        Assert.Equal(1, second.Closes);
    }

    [Fact]
    public async Task AutomaticTimerWakesWaitForChangeOnCooldownExpiryAndPreservesPendingRejection()
    {
        var b = new Backend();
        await using var owner = await b.StartOwner();
        var link = new Link();
        await b.Requested(() => new Request(Task.FromResult<ILink>(link)));
        owner.Clients.Block(owner.Clients.Lookup("192.0.2.1"), 1);
        var blockedRev = owner.Clients.Status().Revision;

        var source = new TaskCompletionSource<ILink>(TaskCreationOptions.RunContinuationsAsynchronously);
        var retry = owner.Clients.ConnectAsync("A", () => source.Task);

        var nextRev = await owner.Clients.WaitForChangeAsync(blockedRev).WaitAsync(Deadline);
        Assert.True(nextRev > blockedRev);
        Assert.Empty(owner.Clients.Status().Devices);

        var late = new Link();
        source.SetResult(late);
        await retry.WaitAsync(Deadline);
        Assert.Equal(1, late.Closes);
        Assert.Empty(owner.Clients.Status().Devices);
    }

    [Fact]
    public async Task AutomaticTimerRearmsWhenRescheduleShortensDeadline()
    {
        var b = new Backend();
        await using var owner = await b.StartOwner();
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var link = new Link { DuringClose = () => closed.TrySetResult() };
        await b.Requested(() => new Request(Task.FromResult<ILink>(link)));
        var sid = owner.Clients.Lookup("192.0.2.1");
        var first = owner.Clients.SchedulePolicy(sid, 60);
        var second = owner.Clients.ReschedulePolicy(sid, first, 1);
        Assert.NotEqual(first, second);
        var rev = owner.Clients.Status().Revision;

        var nextRev = await owner.Clients.WaitForChangeAsync(rev).WaitAsync(Deadline);
        Assert.True(nextRev > rev);
        await closed.Task.WaitAsync(Deadline);
        Assert.Equal(0, owner.Clients.Status().ClientCount);
        Assert.Equal(1, link.Closes);
    }
}
