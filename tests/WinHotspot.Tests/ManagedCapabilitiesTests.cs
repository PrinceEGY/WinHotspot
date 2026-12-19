namespace WinHotspot.Tests;

public class ManagedCapabilitiesTests
{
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
