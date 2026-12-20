using System.Net;
using System.Net.Sockets;
using Windows.Devices.WiFiDirect;

namespace WinHotspot;

internal sealed class DirectLink(WiFiDirectDevice device) : ILink
{
    private Action? left;
    public bool Connected => device.ConnectionStatus == WiFiDirectConnectionStatus.Connected;

    public void Watch(Action disconnected)
    {
        left = disconnected;
        device.ConnectionStatusChanged += Changed;
    }

    public (string?, string?) ReadEndpoints()
    {
        try
        {
            foreach (var pair in device.GetConnectionEndpointPairs())
            {
                if (IPv4(pair.RemoteHostName?.RawName) is { } address)
                    return (address, IPv4(pair.LocalHostName?.RawName));
            }
        }
        catch { /* Endpoint discovery can fail before DHCP completes. Keep the link. */ }
        return (null, null);
    }

    internal static string? IPv4(string? name) =>
        IPAddress.TryParse(name, out var ip) && ip.AddressFamily == AddressFamily.InterNetwork &&
        !ip.ToString().StartsWith("169.254.", StringComparison.Ordinal) ? ip.ToString() : null;

    private void Changed(WiFiDirectDevice sender, object args)
    {
        try { if (!Connected) left?.Invoke(); }
        catch { left?.Invoke(); }
    }

    public void Dispose()
    {
        try { if (left != null) device.ConnectionStatusChanged -= Changed; }
        finally { device.Dispose(); }
    }
}
