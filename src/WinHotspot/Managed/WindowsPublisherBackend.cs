using Windows.Devices.WiFiDirect;
using State = Windows.Devices.WiFiDirect.WiFiDirectAdvertisementPublisherStatus;

namespace WinHotspot;

internal interface IIncomingRequest : IDisposable
{
    string Id { get; }
    Task<ILink> AcquireAsync(CancellationToken token);
}

internal interface IPublisherBackend : IDisposable
{
    void Start(string ssid, string password, Action started, Action<string> ended,
        Func<Func<IIncomingRequest>, Task> requested);
    Task StopAsync();
}

internal sealed class WindowsPublisherBackend : IPublisherBackend
{
    private readonly WiFiDirectAdvertisementPublisher publisher = new();
    private readonly WiFiDirectConnectionListener listener = new();
    private readonly TaskCompletionSource running = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource halted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Action started = null!;
    private Action<string> ended = null!;
    private Func<Func<IIncomingRequest>, Task> requested = null!;
    private bool subscribed, listening, startReturned;

    public void Start(string ssid, string password, Action started, Action<string> ended,
        Func<Func<IIncomingRequest>, Task> requested)
    {
        this.started = started;
        this.ended = ended;
        this.requested = requested;
        var ad = publisher.Advertisement;
        ad.IsAutonomousGroupOwnerEnabled = true;
        ad.LegacySettings.IsEnabled = true;
        ad.LegacySettings.Ssid = ssid;
        ad.LegacySettings.Passphrase.Password = password;
        publisher.StatusChanged += StatusChanged;
        subscribed = true;
        listener.ConnectionRequested += Requested;
        listening = true;
        publisher.Start();
        startReturned = true;
    }

    private void StatusChanged(WiFiDirectAdvertisementPublisher sender,
        WiFiDirectAdvertisementPublisherStatusChangedEventArgs args)
    {
        if (args.Status == State.Started)
        {
            running.TrySetResult();
            started();
        }
        if (args.Status is State.Aborted or State.Stopped)
        {
            halted.TrySetResult();
            ended(args.Error == WiFiDirectError.RadioNotAvailable
                ? "radio_unavailable" : $"{args.Status} ({args.Error})");
        }
    }

    private void Requested(WiFiDirectConnectionListener sender, WiFiDirectConnectionRequestedEventArgs args) =>
        _ = requested(() => new Incoming(args.GetConnectionRequest()));

    private sealed class Incoming(WiFiDirectConnectionRequest request) : IIncomingRequest
    {
        public string Id => request.DeviceInformation.Id;
        public async Task<ILink> AcquireAsync(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var information = request.DeviceInformation;
            var device = await WiFiDirectDevice.FromIdAsync(Id).AsTask(token).ConfigureAwait(false);
            return new DirectLink(device ?? throw new InvalidOperationException(), information);
        }
        public void Dispose() => request.Dispose();
    }

    public async Task StopAsync()
    {
        try
        {
            if (listening) listener.ConnectionRequested -= Requested;
        }
        finally
        {
            if (subscribed && (startReturned || publisher.Status == State.Started))
                await StopPublisherAsync(() => publisher.Status, publisher.Stop, running.Task, halted.Task)
                    .ConfigureAwait(false);
        }
    }

    // A successful Start call can precede Started. An early Stop may be ignored in Created.
    internal static async Task StopPublisherAsync(Func<State> status, Action stop, Task running, Task halted)
    {
        bool Terminal() => halted.IsCompleted || status() is State.Stopped or State.Aborted;
        if (Terminal()) return;
        if (status() == State.Created)
        {
            try { stop(); }
            catch { /* Retry on Started, or observe the terminal event. */ }
            if (Terminal()) return;
            await Task.WhenAny(running, halted).ConfigureAwait(false);
            if (Terminal()) return;
        }
        try { stop(); }
        catch when (Terminal()) { return; }
        finally
        {
            // A stop failure with a still-live publisher must not permit a replacement owner.
            if (!Terminal()) await halted.ConfigureAwait(false);
        }
    }

    public void Dispose()
    {
        if (subscribed) publisher.StatusChanged -= StatusChanged;
    }
}
