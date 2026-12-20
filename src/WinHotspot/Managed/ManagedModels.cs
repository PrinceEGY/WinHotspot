namespace WinHotspot;

/// <summary>Publisher API presence and best-effort conflict checks. Null means unknown.
/// Absence of visible conflicts does not establish adapter support or capacity.</summary>
public sealed record ManagedCapabilities(string WindowsVersion, bool ManagedPublisherApi,
    bool? TetheringActive, bool? DirectInterfaceActive)
{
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
public sealed record ManagedClient(Guid DeviceId, Guid? SessionId, string? Address,
    int GraceSeconds, int BlockSeconds, int RetryCloses)
{
    /// <summary>Use with CancelPolicy to avoid clearing a replacement policy. Null when no policy is active.</summary>
    public Guid? PolicyId { get; init; }
}
/// <summary>ClientCount counts admitted handles. Devices also includes offline devices with pending policies.
/// A null limit means automatic admission. HostAddress may be unknown until DHCP completes.</summary>
public sealed record ManagedStatus(string State, int? Limit, int ClientCount,
    IReadOnlyList<ManagedClient> Devices, int ConnectionErrors, int CloseErrors, string? HostAddress)
{
    /// <summary>Publisher-local change counter for PeerController.WaitForChangeAsync.</summary>
    public long Revision { get; init; }
}

/// <summary>Shutdown outcome. When TimedOut is true, outstanding cleanup still holds the ownership lease.</summary>
public sealed record HotspotTermination(string Reason, bool TimedOut, int ConnectionErrors, int CloseErrors);
