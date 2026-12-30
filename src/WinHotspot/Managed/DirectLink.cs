using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Devices.Enumeration;
using Windows.Devices.WiFiDirect;
using Windows.Storage.Streams;

namespace WinHotspot;

internal sealed class DirectLink(WiFiDirectDevice device, DeviceInformation information) : ILink
{
    private const string InterfaceAddress = "System.Devices.WiFiDirect.InterfaceAddress";
    private Task<string?>? address;
    public string? MacAddress => address is { IsCompletedSuccessfully: true } ? address.Result : null;

    // Some drivers omit the property from the initial request. Request it once
    // for this exact device, without delaying admission or parsing opaque IDs.
    private static async Task<string?> ReadAddressAsync(DeviceInformation info)
    {
        try
        {
            if (info.Properties.TryGetValue(InterfaceAddress, out var value) && FormatAddress(value) is { } mac)
                return mac;
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            var details = await DeviceInformation.CreateFromIdAsync(info.Id, [InterfaceAddress], info.Kind)
                .AsTask(deadline.Token).ConfigureAwait(false);
            if (details != null && details.Properties.TryGetValue(InterfaceAddress, out value)) return FormatAddress(value);
        }
        catch { /* Optional device metadata must never prevent admission. */ }
        return null;
    }

    internal static string? FormatAddress(object? value)
    {
        if (value is IBuffer { Length: 6 } buffer) value = buffer.ToArray();
        return value is byte[] { Length: 6 } bytes && (bytes[0] & 1) == 0 && bytes.Any(b => b != 0)
            ? BitConverter.ToString(bytes).Replace('-', ':') : null;
    }

    private Action? left;
    public bool Connected => device.ConnectionStatus == WiFiDirectConnectionStatus.Connected;

    public void Watch(Action disconnected)
    {
        address = ReadAddressAsync(information);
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
