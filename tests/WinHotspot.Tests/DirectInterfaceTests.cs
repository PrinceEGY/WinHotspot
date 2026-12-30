namespace WinHotspot.Tests;

public class DirectInterfaceTests
{
    private static readonly DirectPort Owner = new(Guid.NewGuid(), WlanRole.GroupOwner, true,
        ["192.0.2.1"]);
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
        Assert.Null(DirectPort.HostHint([client], []));
        Assert.Equal("192.0.2.1", DirectPort.HostHint([Station, Owner], [Station]));
        Assert.Null(DirectPort.HostHint([Owner, denied], []));
        Assert.Null(DirectPort.HostHint([Owner, Owner with { Id = Guid.NewGuid() }], []));
    }
}
