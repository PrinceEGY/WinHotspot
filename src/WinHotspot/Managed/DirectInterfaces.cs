namespace WinHotspot;

// Only operational IP interfaces participate. Never match on descriptions, SSIDs or subnets.
// DOT11_OPERATION_MODE values from windot11.h
internal enum WlanRole
{
    Station = 1, AccessPoint = 2, ExtStation = 4, ExtAccessPoint = 8,
    DirectDevice = 16, GroupOwner = 32, DirectClient = 64
}

internal sealed record DirectPort(Guid Id, WlanRole? Role, bool? Connected, string[] Addresses,
    int? Ipv4Index = null, int? Ipv6Index = null, string? LinkLocal = null,
    int? Channel = null, int? FrequencyMHz = null)
{
    internal bool Owner => Role == WlanRole.GroupOwner && Connected == true;
    internal bool Uncertain => Role == null ||
        (Role is WlanRole.GroupOwner or WlanRole.DirectClient && Connected == null);

    internal static bool? Conflict(DirectPort[]? ports)
    {
        if (ports == null) return null;
        if (ports.Any(p => p.Connected == true && p.Addresses.Length > 0 &&
            p.Role is WlanRole.GroupOwner or WlanRole.DirectClient)) return true;
        return ports.Any(p => p.Uncertain) ? null : false;
    }

    // A channel number alone can occur in more than one band.
    internal string? Band => FrequencyMHz switch
    {
        >= 2400 and <= 2500 => "2.4GHz",
        >= 5150 and < 5925 => "5GHz",
        >= 5925 and <= 7125 => "6GHz",
        _ => null
    };
}

// One per publisher. Relate successive samples by GUID, never by a retained address.
// Resolve runs under the controller lock after membership is rechecked. Native reads do not.
internal sealed class DirectInterfaces(Func<DirectPort[]?> read, DirectPort[]? beforeStart)
{
    private Guid? owner;
    private long issued, applied;
    internal readonly record struct Sample(long Sequence, DirectPort[]? Ports);
    internal Sample Read() => new(Interlocked.Increment(ref issued), read());

    internal (string? Host, ManagedApInterface Interface) Resolve(Sample sample, string[] locals)
    {
        string? endpoint = locals is [var address] ? address : null;
        var unknown = (endpoint, new ManagedApInterface("unknown"));
        if (sample.Sequence <= applied) return (null, new("unknown"));
        applied = sample.Sequence;
        if (sample.Ports is not { } ports || locals.Length > 1) return unknown;

        var candidates = ports.Where(p => p.Owner && (endpoint == null || p.Addresses.Contains(endpoint))).ToArray();
        if (candidates.Length > 1 || ports.Any(p => p.Uncertain &&
            (endpoint == null || p.Addresses.Contains(endpoint)))) return unknown;

        if (candidates is not [var port] || (endpoint == null && owner != null && owner != port.Id))
        {
            if (owner != null && !ports.Any(p => p.Id == owner && (p.Owner || p.Uncertain)))
                return (null, new("lost"));
            if (endpoint != null || ports.Any(p => p.Owner)) return unknown;
            return (null, new("pending"));
        }

        // An owner already visible before startup or a different owner after a reset
        // needs corroboration from a current Wi-Fi Direct endpoint.
        if (endpoint == null && owner == null &&
            (beforeStart == null || beforeStart.Any(p => p.Id == port.Id && (p.Owner || p.Uncertain)))) return unknown;
        owner = port.Id;
        string? host = endpoint ?? (port.Addresses is [var ip] ? ip : null);
        var state = host != null ? "ready" : port.Addresses.Length == 0 ? "pending" : "unknown";
        return (host, new(state, port.Id, port.Ipv4Index, port.Ipv6Index, port.LinkLocal,
            port.Channel, port.Band));
    }
}
