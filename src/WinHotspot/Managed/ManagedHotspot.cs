using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace WinHotspot;

/// <summary>A process-owned, autonomous Wi-Fi Direct legacy AP. Await disposal before starting another publisher.</summary>
public sealed class ManagedHotspot : IAsyncDisposable
{
    // Keep timed-out native owners rooted even if the caller drops its last reference.
    private static readonly Dictionary<IDisposable, ManagedHotspot> drainingLeases = [];
    private readonly IPublisherBackend backend;
    private readonly TimeSpan shutdownTimeout;
    private readonly TimeSpan acquisitionTimeout;
    private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<string> end = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource stopping = new();
    private readonly object gate = new();
    private int requests;
    private bool closing;
    private readonly TaskCompletionSource<HotspotTermination> termination =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Track connections and apply policies for this publisher's lifetime.</summary>
    public PeerController Clients { get; }
    /// <summary>Reports the terminal reason. stop_failed means cleanup failed or exceeded its deadline.</summary>
    public Task<string> Completion { get; private set; } = null!;

    /// <summary>Final diagnostics, including whether cleanup finished within the shutdown deadline.</summary>
    public Task<HotspotTermination> Termination => termination.Task;

    private ManagedHotspot(int? limit, IPublisherBackend backend, Func<string?>? hint,
        TimeSpan shutdownTimeout, TimeSpan acquisitionTimeout)
    {
        this.backend = backend;
        this.shutdownTimeout = shutdownTimeout;
        this.acquisitionTimeout = acquisitionTimeout;
        Clients = new(limit, () => Environment.TickCount64, hint, automaticTimers: true);
    }

    /// <summary>Check publisher API presence, visible conflicts and reported capacity without changing
    /// a network. The optional netsh probe can take several seconds. Call off the UI thread.</summary>
    public static ManagedCapabilities Discover() =>
        ProbeStartup() with { ReportedMaxMobileApClients = CapacityProbe.Read() };

    private static ManagedCapabilities ProbeStartup()
    {
        Guard.Windows();
        return new(Environment.OSVersion.Version.ToString(),
            Windows.Foundation.Metadata.ApiInformation.IsTypePresent(
                "Windows.Devices.WiFiDirect.WiFiDirectAdvertisementPublisher"),
            ConflictProbe.TetheringActive(), DirectAddresses() is { } addresses ? addresses.Length > 0 : null);
    }

    // Optional pre-client hint. A real local endpoint takes precedence once a client arrives.
    private static string[]? DirectAddresses()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up &&
                    n.Description.Contains("Wi-Fi Direct", StringComparison.OrdinalIgnoreCase))
                .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork)
                .Select(a => a.Address.ToString()).Where(a => !a.StartsWith("169.254.", StringComparison.Ordinal))
                .Distinct().ToArray();
        }
        catch (NetworkInformationException) { return null; }
    }

    /// <summary>Start a live offline Wi-Fi Direct access point and wait for the publisher to start.</summary>
    /// <param name="ssid">Network name of 1–32 UTF-8 bytes, excluding control characters and all-whitespace names.</param>
    /// <param name="passphrase">Secret of 8–63 printable ASCII characters. Keep it out of logs.</param>
    /// <param name="limit">Positive software admission limit, or null to leave capacity to Windows.</param>
    /// <param name="cancellationToken">Cancelling during startup interrupts the wait. Cancelling later stops the owner.</param>
    /// <returns>The live owner. Keep it alive and use <c>await using</c> to stop it on scope exit.</returns>
    /// <exception cref="HotspotException">Invalid settings, a visible conflict, unavailable API or failed publisher.</exception>
    /// <exception cref="OperationCanceledException">Cancellation was requested before startup completed.</exception>
    /// <exception cref="TimeoutException">The publisher did not signal readiness within 30 seconds.</exception>
    /// <remarks>Startup can also raise native Windows exceptions. Readiness does not imply an assigned host address.</remarks>
    public static async Task<ManagedHotspot> StartAsync(string ssid, string passphrase,
        int? limit = null, CancellationToken cancellationToken = default)
    {
        Guard.Ssid(ssid);
        Guard.Secret(passphrase);
        if (limit is <= 0) throw new HotspotException("invalid_argument", "Limit must be positive or automatic.");
        cancellationToken.ThrowIfCancellationRequested();
        var lease = Guard.Acquire();
        WindowsPublisherBackend backend;
        try
        {
            ProbeStartup().CheckStartup();
            backend = new();
        }
        catch { lease.Dispose(); throw; }
        return await StartCoreAsync(backend, lease, ssid, passphrase, limit, cancellationToken,
            () => DirectAddresses() is [var address] ? address : null).ConfigureAwait(false);
    }

    internal static async Task<ManagedHotspot> StartCoreAsync(IPublisherBackend backend, IDisposable lease,
        string ssid, string passphrase, int? limit, CancellationToken token, Func<string?>? hint = null,
        TimeSpan? shutdownTimeout = null, TimeSpan? acquisitionTimeout = null)
    {
        var owner = new ManagedHotspot(limit, backend, hint, shutdownTimeout ?? TimeSpan.FromSeconds(10),
            acquisitionTimeout ?? TimeSpan.FromSeconds(30));
        // Even a synchronous terminal callback must not race backend startup or token registration.
        var initialized = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        owner.Completion = owner.RunAsync(lease, initialized.Task);
        try
        {
            try
            {
                token.ThrowIfCancellationRequested();
                backend.Start(ssid, passphrase, () => owner.ready.TrySetResult(), owner.Ended, owner.Requested);
                owner.registration = token.Register(() => owner.Ended("cancelled"));
            }
            finally { initialized.TrySetResult(); }

            await owner.ready.Task.WaitAsync(TimeSpan.FromSeconds(30), token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (owner.end.Task.IsCompleted)
                throw new HotspotException("publisher_failed", await owner.end.Task.ConfigureAwait(false));
            return owner;
        }
        catch
        {
            await owner.DisposeAsync().ConfigureAwait(false);
            if (await owner.Completion.ConfigureAwait(false) == "stop_failed")
                throw new HotspotException("publisher_failed", "Startup failed and cleanup was incomplete.");
            throw;
        }
    }

    private CancellationTokenRegistration registration;

    private void Ended(string reason)
    {
        end.TrySetResult(reason);
        ready.TrySetResult();
    }

    private async Task Requested(Func<IIncomingRequest> open)
    {
        lock (gate)
        {
            if (closing || end.Task.IsCompleted) return;
            requests++;
        }
        try
        {
            using var request = open();
            await Clients.ConnectAsync(request.Id, async () =>
            {
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(stopping.Token);
                attempt.CancelAfter(acquisitionTimeout);
                // A stalled native call still owns its request until it returns. Never abandon a late handle.
                await using var deadline = new Timer(_ =>
                {
                    if (!stopping.IsCancellationRequested) Ended("acquisition_timeout");
                }, null, acquisitionTimeout + TimeSpan.FromSeconds(5), Timeout.InfiniteTimeSpan);
                return await request.AcquireAsync(attempt.Token).ConfigureAwait(false);
            }).ConfigureAwait(false);
        }
        catch { Clients.Error(); }
        finally
        {
            lock (gate)
                if (--requests == 0 && closing) drained.TrySetResult();
        }
    }

    private async Task<string> RunAsync(IDisposable lease, Task initialized)
    {
        var reason = await end.Task.ConfigureAwait(false);
        await initialized.ConfigureAwait(false);
        lock (gate)
        {
            closing = true;
            if (requests == 0) drained.TrySetResult();
        }
        registration.Dispose();
        var close = Clients.BeginStop();
        lock (drainingLeases) drainingLeases.Add(lease, this);
        var cleanup = CleanupAsync(lease, close);
        bool timedOut = false;
        bool clean = false;
        try { clean = await cleanup.WaitAsync(shutdownTimeout).ConfigureAwait(false); }
        catch (TimeoutException)
        {
            // Cleanup retains the lease until all outstanding calls actually finish.
            timedOut = true;
        }
        if (!clean) reason = "stop_failed";
        termination.TrySetResult(new(reason, timedOut, Clients.ConnectionErrors, Clients.CloseErrors));
        return reason;
    }

    private async Task<bool> CleanupAsync(IDisposable lease, Action close)
    {
        var success = true;
        try
        {
            // A synchronous native close must not prevent cancellation or publisher stop.
            await Task.WhenAll(Task.Run(backend.StopAsync), Task.Run(close), stopping.CancelAsync(),
                Clients.Drained, drained.Task).ConfigureAwait(false);
        }
        catch { Clients.Error(); success = false; }
        finally
        {
            try { backend.Dispose(); } catch { Clients.Error(); success = false; }
            stopping.Dispose();
            lease.Dispose();
            lock (drainingLeases) drainingLeases.Remove(lease);
        }
        return success;
    }

    /// <summary>Stop hosting. Inspect Termination before attempting to start a replacement owner.</summary>
    public async ValueTask DisposeAsync()
    {
        end.TrySetResult("disposed");
        await Completion.ConfigureAwait(false);
    }
}
