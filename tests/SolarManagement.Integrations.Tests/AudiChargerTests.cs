using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using SolarManagement.Integrations.Contracts;
using SolarManagement.Providers.AudiCharger;

namespace SolarManagement.Integrations.Tests;

public sealed class AudiChargerTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 4, 9, 0, 0, TimeSpan.Zero);
    private static readonly string Device = Guid.Parse("960a1ee7-fa5b-4123-ae37-de893994dd21").ToString("D");
    private static AudiChargerProvider.BridgeState State(bool charging = false, int battery = 70) =>
        new(Device, true, charging, charging ? 2300 : 0, battery, 80, Now.AddSeconds(-5));

    [Fact]
    public void NormalizesObservedStateWithoutFabricatingPowerSampleTime()
    {
        var state = AudiChargerProvider.Normalize(State(true), Now);
        Assert.True(state.IsOn);
        Assert.Equal(2300, state.CurrentPowerWatts);
        Assert.Null(state.PowerObservedAt);
        Assert.Null(AudiChargerProvider.Normalize(State(true) with { ObservedAt = Now.AddMinutes(-9) }, Now).IsOn);
        Assert.Null(AudiChargerProvider.Normalize(State(true) with { PowerWatts = 0 }, Now).IsOn);
    }

    [Fact]
    public void OnlineConnectionDoesNotMakeAnOldPowerSampleCurrent()
    {
        var old = AudiChargerProvider.Normalize(State(true) with { Online = true, ObservedAt = Now.AddMinutes(-24) }, Now);
        Assert.True(old.Online);
        Assert.Null(old.IsOn);
        Assert.Null(old.CurrentPowerWatts);
        var disconnected = AudiChargerProvider.Normalize(State(true) with { Online = false }, Now);
        Assert.False(disconnected.Online);
        Assert.Null(disconnected.IsOn);
        Assert.Null(disconnected.CurrentPowerWatts);
    }

    [Theory]
    [InlineData(true, "/start")]
    [InlineData(false, "/stop")]
    public async Task SwitchesThroughVerifiedStartStopOnly(bool desired, string route)
    {
        var fake = new Bridge(State(!desired), State(desired));
        await using var provider = Worker(fake);
        var result = await provider.InvokeAsync("socket.set", Command(desired), default);
        Assert.Equal("Acknowledged", result.GetProperty("status").GetString());
        Assert.Equal(new[] { "/state", route }, fake.Paths);
        Assert.Equal(Device, fake.LastCommand.GetProperty("deviceId").GetString());
        Assert.False(fake.LastCommand.TryGetProperty("targetPercent", out _));
    }

    [Fact]
    public async Task DoesNotStartAtCeilingOrWhenUnplugged()
    {
        foreach (var state in new[] { State(battery: 80), State() with { PluggedIn = false } })
        {
            var fake = new Bridge(state, State(true));
            await using var provider = Worker(fake);
            var result = await provider.InvokeAsync("socket.set", Command(true), default);
            Assert.Equal("Rejected", result.GetProperty("status").GetString());
            Assert.Equal(new[] { "/state" }, fake.Paths);
        }
    }

    [Fact]
    public async Task AcceptedWithoutMatchingPowerIsUncertain()
    {
        var fake = new Bridge(State(), State()) { Result = "confirmed" };
        await using var provider = Worker(fake);
        var result = await provider.InvokeAsync("socket.set", Command(true), default);
        Assert.Equal("Uncertain", result.GetProperty("status").GetString());
        Assert.Equal(2, fake.Paths.Count);
    }

    [Fact]
    public async Task RejectsWrongVehicleBeforeDispatch()
    {
        var fake = new Bridge(State(), State(true));
        await using var provider = Worker(fake);
        await Assert.ThrowsAsync<InvalidOperationException>(() => provider.InvokeAsync("socket.set",
            Command(true, Guid.NewGuid().ToString("D")), default));
        Assert.Equal(new[] { "/state" }, fake.Paths);
    }

    [Fact]
    public async Task ExplicitRefreshNeverUsesStartOrStop()
    {
        var fake = new Bridge(State(), State(true));
        await using var provider = Worker(fake);
        var result = await provider.InvokeAsync("socket.refresh", IntegrationJson.Element(new { remoteId = Device, channel = "" }), default);
        Assert.True(result.GetProperty("isOn").GetBoolean());
        Assert.Equal(new[] { "/state", "/refresh" }, fake.Paths);
        Assert.Equal(Device, fake.LastCommand.GetProperty("deviceId").GetString());
        Assert.False(fake.LastCommand.TryGetProperty("commandId", out _));
    }

    private static AudiChargerProvider Worker(Bridge bridge)
    {
        var config = new WorkerConfiguration(AudiChargerProvider.ProviderId, Guid.NewGuid(), 1, 1,
            new(IntegrationJson.Element(new { }), new Dictionary<string, string> { ["bridgeKey"] = new string('a', 43) }), []);
        return new AudiChargerProvider(config, new HttpClient(bridge), new FrozenClock());
    }

    private static JsonElement Command(bool isOn, string? remote = null) =>
        IntegrationJson.Element(new { remoteId = remote ?? Device, channel = "", isOn, commandId = Guid.NewGuid().ToString("D") });

    private sealed class FrozenClock : TimeProvider { public override DateTimeOffset GetUtcNow() => Now; }
    private sealed class Bridge(AudiChargerProvider.BridgeState before, AudiChargerProvider.BridgeState after) : HttpMessageHandler
    {
        public List<string> Paths { get; } = [];
        public string Result { get; init; } = "confirmed";
        public JsonElement LastCommand { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            Paths.Add(path);
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            if (request.Content is not null)
                LastCommand = await request.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: ct);
            return new(HttpStatusCode.OK) { Content = path == "/state" ? JsonContent.Create(before) : path == "/refresh" ? JsonContent.Create(after) : JsonContent.Create(new { status = Result, state = after }) };
        }
    }
}
