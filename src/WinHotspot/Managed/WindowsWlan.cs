using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace WinHotspot;

// Wi-Fi Direct virtual ports can be missing from WlanEnumInterfaces. Query each
// operational wireless IP interface by GUID, including ports absent from that list.
internal static class WindowsWlan
{
    // WLAN_INTF_OPCODE, wlanapi.h
    private enum Opcode { State = 6, Channel = 8, OperationMode = 12, RealtimeQuality = 19 }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("wlanapi.dll")]
    private static extern uint WlanOpenHandle(uint version, IntPtr reserved, out uint negotiated, out IntPtr handle);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("wlanapi.dll")]
    private static extern uint WlanCloseHandle(IntPtr handle, IntPtr reserved);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("wlanapi.dll")]
    private static extern uint WlanQueryInterface(IntPtr handle, in Guid id, Opcode opcode,
        IntPtr reserved, out uint size, out IntPtr data, IntPtr valueType);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("wlanapi.dll")]
    private static extern void WlanFreeMemory(IntPtr data);

    private static int? Query(IntPtr handle, Guid id, Opcode opcode)
    {
        if (WlanQueryInterface(handle, in id, opcode, IntPtr.Zero, out var size, out var data, IntPtr.Zero) != 0 ||
            data == IntPtr.Zero) return null;
        try
        {
            if (opcode != Opcode.RealtimeQuality) return size == 4 ? Marshal.ReadInt32(data) : null;
            // WLAN_REALTIME_CONNECTION_QUALITY has six DWORDs followed by linksInfo.
            // Use only a single link, with frequency in MHz after its padded UCHAR link ID.
            return size >= 32 && Marshal.ReadInt32(data, 20) == 1 ? Marshal.ReadInt32(data, 28) : null;
        }
        finally { WlanFreeMemory(data); }
    }

    internal static DirectPort[]? Read()
    {
        try
        {
            if (WlanOpenHandle(2, IntPtr.Zero, out _, out var handle) != 0) return null;
            try
            {
                return NetworkInterface.GetAllNetworkInterfaces()
                    // Lightweight filter interfaces can mirror the port's Up state but
                    // have neither IP stack. They cannot host an IP endpoint.
                    .Where(n => n.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 &&
                        n.OperationalStatus == OperationalStatus.Up &&
                        (n.Supports(NetworkInterfaceComponent.IPv4) || n.Supports(NetworkInterfaceComponent.IPv6)))
                    .Select(n => ReadPort(handle, n)).ToArray();
            }
            finally { WlanCloseHandle(handle, IntPtr.Zero); }
        }
        catch (Exception e) when (e is NetworkInformationException or UnauthorizedAccessException
            or NotSupportedException or DllNotFoundException or EntryPointNotFoundException or FormatException)
        {
            return null;
        }
    }

    // One IP stack can be unavailable during reconfiguration. Keep the other
    // family's index and the port's independently observed role and addresses.
    internal static int? ReadIndex(Func<int?> read)
    {
        try
        {
            var index = read();
            return index > 0 ? index : null;
        }
        catch (Exception e) when (e is NetworkInformationException or NotSupportedException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static DirectPort ReadPort(IntPtr handle, NetworkInterface adapter)
    {
        var id = Guid.Parse(adapter.Id);
        WlanRole? role = Query(handle, id, Opcode.OperationMode) is int mode && Enum.IsDefined((WlanRole)mode)
            ? (WlanRole)mode : null;
        bool? connected = Query(handle, id, Opcode.State) switch { 1 => true, 0 or 4 => false, _ => null };
        var properties = adapter.GetIPProperties();
        var preferred = properties.UnicastAddresses
            .Where(a => a.DuplicateAddressDetectionState == DuplicateAddressDetectionState.Preferred)
            .Select(a => a.Address).ToArray();
        var addresses = preferred.Where(a => a.AddressFamily == AddressFamily.InterNetwork)
            .Select(a => DirectLink.IPv4(a.ToString())).OfType<string>().Distinct().ToArray();
        if (role != WlanRole.GroupOwner || connected != true) return new(id, role, connected, addresses);

        var v4 = adapter.Supports(NetworkInterfaceComponent.IPv4) ? ReadIndex(() => properties.GetIPv4Properties()?.Index) : null;
        var v6 = adapter.Supports(NetworkInterfaceComponent.IPv6) ? ReadIndex(() => properties.GetIPv6Properties()?.Index) : null;
        var local = preferred.Where(a => a.IsIPv6LinkLocal && a.ScopeId > 0 && a.ScopeId == v6).ToArray();
        var channel = Query(handle, id, Opcode.Channel);
        return new(id, role, connected, addresses, v4, v6, local is [var link] ? link.ToString() : null,
            channel is > 0 and <= 255 ? channel : null, Query(handle, id, Opcode.RealtimeQuality));
    }
}
