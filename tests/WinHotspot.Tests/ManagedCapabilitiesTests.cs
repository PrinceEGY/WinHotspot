namespace WinHotspot.Tests;

public class ManagedCapabilitiesTests
{
    [Fact]
    public void CapacityUsesTheMobileApFieldAndDoesNotGateStartup()
    {
        const string report = """
            Wireless Device Capabilities
            Interface name: Wi-Fi
                P2P GO ports count            : 1
                P2P Clients Port Count        : 1
                P2P Max Mobile AP Clients     : 10
            """;
        var result = new ManagedCapabilities("test", true, false, false)
        {
            ReportedMaxMobileApClients = CapacityProbe.Parse(report)
        };
        Assert.Equal(10, result.ReportedMaxMobileApClients);
        result.CheckStartup();
    }

    [Theory]
    [InlineData("")]
    [InlineData("P2P Max Mobile AP Clients : 10")]
    [InlineData("Interface name: Wi-Fi\nP2P Clients Port Count : 1")]
    [InlineData("Interface name: Wi-Fi\nP2P Max Mobile AP Clients : 10\nInterface name: USB")]
    [InlineData("Interface name: Wi-Fi\nP2P Max Mobile AP Clients : 10\nP2P Max Mobile AP Clients : 8")]
    [InlineData("Interface name: Wi-Fi\nP2P Max Mobile AP Clients : 0")]
    [InlineData("Interface name: Wi-Fi\nP2P Max Mobile AP Clients : -1")]
    [InlineData("Interface name: Wi-Fi\nP2P Max Mobile AP Clients : 9999999999")]
    [InlineData("Interface name: Wi-Fi\nP2P Max Mobile AP Clients : 10 clients")]
    [InlineData("Nom de l'interface : Wi-Fi\nMaximum de clients : 10")]
    public void UnknownCapacityIsNotGuessed(string report) => Assert.Null(CapacityProbe.Parse(report));

    [Theory]
    [InlineData(false, null, null, "unsupported")]
    [InlineData(true, true, false, "busy")]
    [InlineData(true, null, true, "busy")]
    [InlineData(true, true, true, "busy")]
    [InlineData(true, false, false, null)]
    [InlineData(true, null, null, null)]
    [InlineData(true, null, false, null)]
    [InlineData(true, false, null, null)]
    public void StartupDecisionUsesOnlyKnownConflicts(bool publisher, bool? tethering,
        bool? directInterface, string? expectedError)
    {
        var probe = new ManagedCapabilities("test", publisher, tethering, directInterface);
        if (expectedError == null) probe.CheckStartup();
        else Assert.Equal(expectedError, Assert.Throws<HotspotException>(probe.CheckStartup).Code);
    }

    [Fact]
    public void PublicApiHasOnlyOneHotspotOwner()
    {
        var types = typeof(ManagedHotspot).Assembly.GetExportedTypes();
        Assert.Equal(typeof(ManagedHotspot), Assert.Single(types, t => t.Name.EndsWith("Hotspot", StringComparison.Ordinal)));
        Assert.DoesNotContain(types, t => t.Name.StartsWith("Mobile", StringComparison.Ordinal));
    }
}
