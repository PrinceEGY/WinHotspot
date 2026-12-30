namespace WinHotspot;

// Only operational IP interfaces participate. Never match on descriptions, SSIDs or subnets.
// DOT11_OPERATION_MODE values from windot11.h
internal enum WlanRole
{
    Station = 1, AccessPoint = 2, ExtStation = 4, ExtAccessPoint = 8,
    DirectDevice = 16, GroupOwner = 32, DirectClient = 64
}

internal sealed record DirectPort(Guid Id, WlanRole? Role, bool? Connected, string[] Addresses)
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

    internal static string? HostHint(DirectPort[]? ports, DirectPort[]? beforeStart)
    {
        if (ports == null || beforeStart == null || ports.Any(p => p.Uncertain)) return null;
        if (ports.Where(p => p.Owner).ToArray() is not [var port] ||
            beforeStart.Any(p => p.Id == port.Id && (p.Owner || p.Uncertain))) return null;
        return port.Addresses is [var address] ? address : null;
    }
}
