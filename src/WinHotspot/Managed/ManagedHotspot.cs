using System.Net.NetworkInformation;
using System.Net.Sockets;
using Windows.Devices.WiFiDirect;
using PublisherState = Windows.Devices.WiFiDirect.WiFiDirectAdvertisementPublisherStatus;

namespace WinHotspot;

/// <summary>A process-owned, autonomous Wi-Fi Direct legacy AP. Await disposal before starting another publisher.</summary>
public sealed class ManagedHotspot : IAsyncDisposable
{
    private readonly WiFiDirectAdvertisementPublisher publisher = new();
    private readonly WiFiDirectConnectionListener listener = new();
    private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<string> end = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource halted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource stopping = new();
    private readonly object gate = new();
    private int requests;
    private bool closing;
    private bool startCalled;

    /// <summary>Track connections and apply policies for this publisher's lifetime.</summary>
    public PeerController Clients { get; }
    /// <summary>Completes after cleanup. Includes the terminal publisher status or cancellation reason.</summary>
    public Task<string> Completion { get; private set; } = null!;

    private ManagedHotspot(int? limit) => Clients = new(limit, () => Environment.TickCount64, () =>
        DirectAddresses() is [var address] ? address : null);

    /// <summary>Check publisher API presence and visible conflicts without starting or changing a network.</summary>
    public static ManagedCapabilities Discover()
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

    /// <summary>The cancellation token controls the entire session, including startup.</summary>
    public static async Task<ManagedHotspot> StartAsync(string ssid, string passphrase,
        int? limit = null, CancellationToken cancellationToken = default)
    {
        Guard.Ssid(ssid);
        Guard.Secret(passphrase);
        if (limit is <= 0) throw new HotspotException("invalid_argument", "Limit must be positive or automatic.");
        cancellationToken.ThrowIfCancellationRequested();
        var lease = Guard.Acquire();
        ManagedHotspot owner;
        try
        {
            Discover().CheckStartup();
            owner = new(limit);
        }
        catch { lease.Dispose(); throw; }

        owner.Completion = owner.RunAsync(lease);
        try
        {
            var ad = owner.publisher.Advertisement;
            ad.IsAutonomousGroupOwnerEnabled = true;
            ad.LegacySettings.IsEnabled = true;
            ad.LegacySettings.Ssid = ssid;
            ad.LegacySettings.Passphrase.Password = passphrase;
            owner.publisher.StatusChanged += owner.StatusChanged;
            owner.listener.ConnectionRequested += owner.Requested;
            cancellationToken.ThrowIfCancellationRequested();
            owner.startCalled = true;
            owner.publisher.Start();
            await owner.ready.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
            if (owner.end.Task.IsCompleted)
                throw new HotspotException("publisher_failed", await owner.end.Task.ConfigureAwait(false));
            lock (owner.gate)
            {
                if (!owner.closing)
                    owner.registration = cancellationToken.Register(() => owner.end.TrySetResult("cancelled"));
            }
            return owner;
        }
        catch
        {
            await owner.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private CancellationTokenRegistration registration;

    private void StatusChanged(WiFiDirectAdvertisementPublisher sender,
        WiFiDirectAdvertisementPublisherStatusChangedEventArgs args)
    {
        if (args.Status == PublisherState.Started) ready.TrySetResult();
        if (args.Status is PublisherState.Aborted or PublisherState.Stopped)
        {
            var reason = $"{args.Status} ({args.Error})";
            end.TrySetResult(reason);
            ready.TrySetResult();
            halted.TrySetResult();
        }
    }

    private async void Requested(WiFiDirectConnectionListener sender, WiFiDirectConnectionRequestedEventArgs args)
    {
        lock (gate)
        {
            if (closing) return;
            requests++;
        }
        try
        {
            using var request = args.GetConnectionRequest();
            var id = request.DeviceInformation.Id;
            await Clients.ConnectAsync(id, async () =>
            {
                stopping.Token.ThrowIfCancellationRequested();
                var device = await WiFiDirectDevice.FromIdAsync(id).AsTask(stopping.Token).ConfigureAwait(false);
                return new DirectLink(device ?? throw new InvalidOperationException());
            }).ConfigureAwait(false);
        }
        catch { Clients.Error(); }
        finally
        {
            lock (gate)
                if (--requests == 0 && closing) drained.TrySetResult();
        }
    }

    private async Task<string> RunAsync(IDisposable lease)
    {
        using var timer = new Timer(_ => Clients.Tick(), null, 100, 100);
        var reason = await end.Task.ConfigureAwait(false);
        lock (gate)
        {
            closing = true;
            if (requests == 0) drained.TrySetResult();
        }
        try
        {
            registration.Dispose();
            await timer.DisposeAsync().ConfigureAwait(false);
            try { listener.ConnectionRequested -= Requested; } catch { Clients.Error(); }
            Clients.Stop();
            try { stopping.Cancel(); } catch { Clients.Error(); }
            try
            {
                if (startCalled && publisher.Status is not (PublisherState.Aborted or PublisherState.Stopped))
                {
                    publisher.Stop();
                    await halted.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                }
            }
            catch { reason = "stop_failed"; }
            try { publisher.StatusChanged -= StatusChanged; } catch { Clients.Error(); }
            try
            {
                await drained.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                stopping.Dispose();
            }
            catch (TimeoutException)
            {
                // A late acquisition still observes Clients.Stop() and disposes the returned handle.
                _ = drained.Task.ContinueWith(_ => stopping.Dispose(), TaskScheduler.Default);
                reason = "stop_failed";
            }
            return reason;
        }
        finally { lease.Dispose(); }
    }

    /// <summary>Stop the publisher and release owned connections. Check Completion for the terminal reason.</summary>
    public async ValueTask DisposeAsync()
    {
        end.TrySetResult("disposed");
        await Completion.ConfigureAwait(false);
    }
}
