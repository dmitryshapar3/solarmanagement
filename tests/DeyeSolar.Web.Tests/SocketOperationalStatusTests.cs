using DeyeSolar.Web.Integrations;
using SolarManagement.Integrations.Contracts;
using Xunit;

namespace DeyeSolar.Web.Tests;

public sealed class SocketOperationalStatusTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 4, 8, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("audi.charger", true, 5700, "charging")]
    [InlineData("audi.charger", false, 0, "idle")]
    [InlineData("shelly.cloud", true, 2300, "active")]
    [InlineData("shelly.cloud", true, 0, "idle")]
    [InlineData("audi.charger", null, 0, "unknown")]
    [InlineData("shelly.cloud", true, null, "unknown")]
    public void FreshPowerAndConnectivityStaySeparate(string provider, bool? on, int? watts, string expected)
    {
        var sample = new ProviderSocketTelemetry("test", null, on, true, watts, Now, Now)
            { OperatingProfile = provider == "audi.charger" ? "electric_vehicle_charging" : "electric_load" };
        Assert.Equal((expected, (string?)null), SocketOperationalStatus.Assess(sample, Now));
        Assert.Equal(("unknown", (string?)null), SocketOperationalStatus.Assess(sample with { Online = false }, Now));
        Assert.Equal(("unknown", (string?)null), SocketOperationalStatus.Assess(sample, Now.AddMinutes(11)));
    }

    [Fact]
    public void FreshDirectPlugReadCanShowLoadWithoutAnExactMeterTimestamp()
    {
        var sample = new ProviderSocketTelemetry("test", null, true, true, 250, null, Now);
        Assert.Equal(("active", (string?)null), SocketOperationalStatus.Assess(sample, Now));
        Assert.Equal(("idle", (string?)null), SocketOperationalStatus.Assess(sample with { CurrentPowerWatts = 0 }, Now));
        Assert.Equal(("unknown", (string?)null), SocketOperationalStatus.Assess(sample with { OperatingProfile = "electric_vehicle_charging" }, Now));
        Assert.Equal(("unknown", (string?)null), SocketOperationalStatus.Assess(sample, Now.AddMinutes(11)));
    }

    [Fact]
    public void ExplicitFreshAllowlistedFaultTakesPrecedenceOverPower()
    {
        var sample = new ProviderSocketTelemetry("test", null, null, true, 500, Now, Now)
            { OperationalErrorCode = "audi_charging_error" };
        Assert.Equal(("error", "audi_charging_error"), SocketOperationalStatus.Assess(sample, Now));
        Assert.Equal(("error", "device_reported_error"), SocketOperationalStatus.Assess(sample with { ObservedAt = null, OperationalErrorObservedAt = Now, OperationalErrorCode = "device_reported_error" }, Now));
        Assert.Equal(("unknown", (string?)null), SocketOperationalStatus.Assess(sample, Now.AddMinutes(11)));
    }
}
