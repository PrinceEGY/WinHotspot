namespace WinHotspot;

/// <summary>Publisher API presence and best-effort conflict checks. Null means unknown.
/// Absence of visible conflicts does not establish adapter support or capacity.</summary>
/// <param name="WindowsVersion">OS version reported by the current process.</param>
/// <param name="ManagedPublisherApi">Whether Windows exposes the Wi-Fi Direct publisher type.</param>
/// <param name="TetheringActive">True if tethering is active or transitioning. Null if the check failed.</param>
/// <param name="DirectInterfaceActive">True if an active Wi-Fi Direct interface has IPv4. Null if unknown.</param>
public sealed record ManagedCapabilities(string WindowsVersion, bool ManagedPublisherApi,
    bool? TetheringActive, bool? DirectInterfaceActive)
{
    /// <summary>The Wi-Fi Direct publisher cannot request a per-session band.</summary>
    public bool BandSelectionSupported => false;

    /// <summary>Windows' reported P2P Mobile AP client maximum for a single interface, or null if
    /// unavailable or ambiguous. This hint neither verifies Wi-Fi Direct capacity nor limits admission.</summary>
    public int? ReportedMaxMobileApClients { get; init; }

    internal void CheckStartup()
    {
        if (!ManagedPublisherApi)
            throw new HotspotException("unsupported", "Wi-Fi Direct publisher API unavailable.");
        if (TetheringActive == true)
            throw new HotspotException("busy", "Turn off Windows Mobile Hotspot before starting Wi-Fi Direct.");
        if (DirectInterfaceActive == true)
            throw new HotspotException("busy", "An active Wi-Fi Direct interface already has an IPv4 address.");
    }
}

/// <summary>A device in this publisher. SessionId changes on reconnect and is null while offline.
/// RetryCloses counts attempts to close blocked retries, not verified disconnections.</summary>
/// <param name="DeviceId">Publisher-local device identity for policy cancellation. A phone can change identity.</param>
/// <param name="SessionId">Target for disconnect, block or schedule. Null while offline and replaced on rejoin.</param>
/// <param name="Address">Observed IPv4 address, or null while unknown or offline. Never reuse for delayed actions.</param>
/// <param name="GraceSeconds">Seconds remaining until scheduled release, rounded up. Zero if unscheduled.</param>
/// <param name="BlockSeconds">Remaining active cooldown, rounded up. Zero during grace or when unblocked.</param>
/// <param name="RetryCloses">Retry close attempts across policies since this device record was created.</param>
public sealed record ManagedClient(Guid DeviceId, Guid? SessionId, string? Address,
    int GraceSeconds, int BlockSeconds, int RetryCloses)
{
    /// <summary>Optional Wi-Fi Direct interface address for this connection. May be randomized. Never use for authentication.</summary>
    public string? MacAddress { get; init; }

    /// <summary>Use with CancelPolicy or ReschedulePolicy to avoid acting on a replacement policy. Null when no policy is active.</summary>
    public Guid? PolicyId { get; init; }
}
/// <summary>ClientCount counts admitted handles. Devices also includes offline devices with pending policies.
/// A null limit means automatic admission. HostAddress may be unknown until DHCP completes.</summary>
/// <param name="State">Controller state, running or closed. For the final outcome await <see cref="ManagedHotspot.Termination"/>.</param>
/// <param name="Limit">Software admission limit, or null for automatic. Existing clients can exceed a lowered limit.</param>
/// <param name="ClientCount">Admitted handles, excluding pending requests and offline policies.</param>
/// <param name="Devices">Tracked connections and offline devices with an active schedule or cooldown.</param>
/// <param name="ConnectionErrors">Connection processing failures and rejected excess requests since startup.</param>
/// <param name="CloseErrors">Handle close failures observed since startup.</param>
/// <param name="HostAddress">Local IPv4 endpoint or best-effort interface hint. Null if unknown or ambiguous.</param>
public sealed record ManagedStatus(string State, int? Limit, int ClientCount,
    IReadOnlyList<ManagedClient> Devices, int ConnectionErrors, int CloseErrors, string? HostAddress)
{
    /// <summary>Local group owner observation, independent of publisher state. Null in simulation or after stop.</summary>
    public ManagedApInterface? ApInterface { get; init; }

    /// <summary>Publisher-local change counter for PeerController.WaitForChangeAsync.</summary>
    public long Revision { get; init; }
}

/// <summary>Shutdown outcome. When TimedOut is true, outstanding cleanup still holds the ownership lease.</summary>
/// <param name="Reason">Terminal reason such as disposed, cancelled, acquisition_timeout, stop_failed or a Windows publisher status.</param>
/// <param name="TimedOut">Whether cleanup exceeded the reporting deadline. Native work can continue afterward.</param>
/// <param name="ConnectionErrors">Errors observed by the time shutdown reported its outcome.</param>
/// <param name="CloseErrors">Failed handle closes observed by reporting time, even for an orderly stop.</param>
public sealed record HotspotTermination(string Reason, bool TimedOut, int ConnectionErrors, int CloseErrors);

/// <summary>A fresh, best-effort observation of the local Wi-Fi Direct group owner.</summary>
/// <param name="State">pending, ready, lost or unknown. Ready only describes local IPv4 availability.</param>
/// <param name="Id">Network interface GUID, if confidently associated with this publisher.</param>
/// <param name="Ipv4Index">Current IPv4 interface index, if supported.</param>
/// <param name="Ipv6Index">Current IPv6 interface index for scoped addresses, if supported.</param>
/// <param name="LinkLocalAddress">Unique preferred IPv6 link-local address including its numeric scope.</param>
/// <param name="Channel">Operating channel reported for this port, if available.</param>
/// <param name="Band">2.4GHz, 5GHz or 6GHz when a single link reports a recognized frequency.</param>
public sealed record ManagedApInterface(string State, Guid? Id = null, int? Ipv4Index = null,
    int? Ipv6Index = null, string? LinkLocalAddress = null, int? Channel = null, string? Band = null);
