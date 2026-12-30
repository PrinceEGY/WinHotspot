namespace WinHotspot.Tests;

public class DirectInterfaceTests
{
    private static readonly DirectPort Owner = new(Guid.NewGuid(), WlanRole.GroupOwner, true,
        ["192.0.2.1"], 7, 11, "fe80::1%11", 1, 2412);
    private static readonly DirectPort Station = new(Guid.NewGuid(), WlanRole.ExtStation, true, ["198.51.100.1"]);

    [Fact]
    public void OnlyConfirmedDirectRolesWithAddressesConflict()
    {
        var client = Station with { Role = WlanRole.DirectClient };
        var denied = Station with { Role = null };
        Assert.False(DirectPort.Conflict([Station]));
        Assert.False(DirectPort.Conflict([Owner with { Addresses = [] }]));
        Assert.True(DirectPort.Conflict([Station, Owner, denied]));
        Assert.True(DirectPort.Conflict([client]));
        Assert.Null(DirectPort.Conflict(null));
        Assert.Null(DirectPort.Conflict([Owner with { Connected = null }]));
        Assert.Null(DirectPort.Conflict([denied]));
        var ports = new DirectInterfaces(() => [client], []);
        Assert.Null(ports.Resolve(ports.Read(), []).Host);
    }

    [Fact]
    public void DisconnectedPortsAreDistinctFromFailedQueries()
    {
        var idle = Owner with { Connected = false, Addresses = [] };
        var idleClient = Station with { Role = WlanRole.DirectClient, Connected = false, Addresses = [] };
        DirectPort[] ports = [idle, idleClient];
        Assert.False(DirectPort.Conflict(ports));
        var interfaces = new DirectInterfaces(() => ports, ports);
        Assert.Equal(new ManagedApInterface("pending"), interfaces.Resolve(interfaces.Read(), []).Interface);

        ports = [Owner, idleClient];
        var ready = interfaces.Resolve(interfaces.Read(), []);
        Assert.Equal("ready", ready.Interface.State);
        Assert.Equal("192.0.2.1", ready.Host);

        ports = [Owner with { Connected = null }];
        Assert.Equal(new ManagedApInterface("unknown"), interfaces.Resolve(interfaces.Read(), []).Interface);
        ports = [idle];
        var lost = interfaces.Resolve(interfaces.Read(), []);
        Assert.Equal(new ManagedApInterface("lost"), lost.Interface);
        Assert.Null(lost.Host);
    }

    [Fact]
    public void MultipleAddressesNeedACurrentEndpoint()
    {
        var port = Owner with { Addresses = ["192.0.2.1", "192.0.2.2"] };
        var interfaces = new DirectInterfaces(() => [port], []);
        var ambiguous = interfaces.Resolve(interfaces.Read(), []);
        Assert.Equal("unknown", ambiguous.Interface.State);
        Assert.Null(ambiguous.Host);
        var ready = interfaces.Resolve(interfaces.Read(), ["192.0.2.2"]);
        Assert.Equal("192.0.2.2", ready.Host);
        Assert.Equal("ready", ready.Interface.State);
    }

    [Fact]
    public void OptionalIndexesCanBeMissingIndependently()
    {
        Assert.Null(WindowsWlan.ReadIndex(() => throw new System.Net.NetworkInformation.NetworkInformationException()));
        Assert.Null(WindowsWlan.ReadIndex(() => throw new UnauthorizedAccessException()));
        Assert.Null(WindowsWlan.ReadIndex(() => null));
        Assert.Null(WindowsWlan.ReadIndex(() => 0));
        Assert.Null(WindowsWlan.ReadIndex(() => -1));
        Assert.Equal(11, WindowsWlan.ReadIndex(() => 11));
    }

    [Fact]
    public void MultipleOwnersNeedUniqueEndpointEvidence()
    {
        var other = Owner with { Id = Guid.NewGuid(), Addresses = ["203.0.113.1"] };
        var interfaces = new DirectInterfaces(() => [Station, other, Owner], []);
        var ambiguous = interfaces.Resolve(interfaces.Read(), []);
        Assert.Null(ambiguous.Host);
        Assert.Equal(new ManagedApInterface("unknown"), ambiguous.Interface);
        var actual = interfaces.Resolve(interfaces.Read(), Owner.Addresses);
        Assert.Equal(Owner.Id, actual.Interface.Id);
        Assert.Equal("192.0.2.1", actual.Host);
        var duplicate = new DirectInterfaces(() => [Owner, other with { Addresses = Owner.Addresses }], []);
        var endpoint = duplicate.Resolve(duplicate.Read(), Owner.Addresses);
        Assert.Equal("192.0.2.1", endpoint.Host);
        Assert.Null(endpoint.Interface.Id);
    }

    [Fact]
    public void PreexistingPortOrDeniedQueryDoesNotSupplyAnAddressHint()
    {
        var existing = new DirectInterfaces(() => [Owner], [Owner with { Addresses = [] }]);
        Assert.Null(existing.Resolve(existing.Read(), []).Host);
        var denied = new DirectInterfaces(() => [Owner, Station with { Role = null }], []);
        Assert.Null(denied.Resolve(denied.Read(), []).Host);
        var missingBaseline = new DirectInterfaces(() => [Owner], null);
        Assert.Null(missingBaseline.Resolve(missingBaseline.Read(), []).Host);
        Assert.Equal(Owner.Id, missingBaseline.Resolve(missingBaseline.Read(), Owner.Addresses).Interface.Id);
        var unknown = new DirectInterfaces(() => null, []);
        Assert.Equal("192.0.2.1", unknown.Resolve(unknown.Read(), Owner.Addresses).Host);
    }

    [Fact]
    public void ReplacementRequiresConfirmationAndLateSampleCannotRestoreOldMetadata()
    {
        var current = Owner;
        var interfaces = new DirectInterfaces(() => [current], []);
        interfaces.Resolve(interfaces.Read(), []);
        var late = interfaces.Read();
        current = Owner with { Id = Guid.NewGuid(), Addresses = ["203.0.113.1"], Ipv4Index = 27, Channel = 149 };
        var lost = interfaces.Resolve(interfaces.Read(), []);
        Assert.Equal(new ManagedApInterface("lost"), lost.Interface);
        Assert.Null(lost.Host);
        var replacement = interfaces.Resolve(interfaces.Read(), current.Addresses);
        Assert.Equal(current.Id, replacement.Interface.Id);
        Assert.Equal(27, replacement.Interface.Ipv4Index);
        Assert.Equal(149, replacement.Interface.Channel);
        Assert.Null(interfaces.Resolve(late, Owner.Addresses).Host);
        Assert.Equal("203.0.113.1", interfaces.Resolve(interfaces.Read(), []).Host);
    }

    [Theory]
    [InlineData(2412, "2.4GHz")]
    [InlineData(5955, "6GHz")]
    [InlineData(null, null)]
    [InlineData(999, null)]
    public void SameChannelDoesNotImplySameBand(int? frequency, string? expected)
    {
        var port = Owner with { FrequencyMHz = frequency };
        Assert.Equal(1, port.Channel);
        Assert.Equal(expected, port.Band);
    }

    [Fact]
    public void DeviceAddressRequiresSixUnicastBytes()
    {
        Assert.Equal("02:10:20:30:40:AB", DirectLink.FormatAddress(new byte[] { 2, 16, 32, 48, 64, 171 }));
        Assert.Null(DirectLink.FormatAddress(null));
        Assert.Null(DirectLink.FormatAddress(new byte[6]));
        Assert.Null(DirectLink.FormatAddress(new byte[] { 1, 2, 3, 4, 5, 6 }));
        Assert.Null(DirectLink.FormatAddress(new byte[] { 2, 3, 4, 5 }));
        Assert.Null(DirectLink.FormatAddress("WiFiDirect#02:10:20:30:40:AB"));
    }
}
