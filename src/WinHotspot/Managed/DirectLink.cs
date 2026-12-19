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
                if (!IPAddress.TryParse(pair.RemoteHostName?.RawName, out var ip) ||
                    ip.AddressFamily != AddressFamily.InterNetwork) continue;
                return (ip.ToString(), pair.LocalHostName?.RawName);
            }
        }
        catch { /* Endpoint discovery can fail before DHCP completes. Keep the link. */ }
        return (null, null);
    }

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
