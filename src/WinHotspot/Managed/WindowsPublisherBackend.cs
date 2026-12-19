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
        if (args.Status == State.Started) started();
        if (args.Status is State.Aborted or State.Stopped)
        {
            ended($"{args.Status} ({args.Error})");
            halted.TrySetResult();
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
            var device = await WiFiDirectDevice.FromIdAsync(Id).AsTask(token).ConfigureAwait(false);
            return new DirectLink(device ?? throw new InvalidOperationException());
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
            if (subscribed && publisher.Status is not (State.Stopped or State.Aborted) &&
                (startReturned || publisher.Status == State.Started))
            {
                // Even if Stop throws, do not allow a new owner until Windows confirms termination.
                try { publisher.Stop(); }
                finally { await halted.Task.ConfigureAwait(false); }
            }
        }
    }

    public void Dispose()
    {
        if (subscribed) publisher.StatusChanged -= StatusChanged;
    }
}
