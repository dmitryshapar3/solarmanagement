using DeyeSolar.Web.Tenancy;
using System.Security.Claims;
using System.Text.Json;
using DeyeSolar.Domain.Models;
using DeyeSolar.Web.Auth;
using DeyeSolar.Web.Data;
using DeyeSolar.Web.Integrations;
using DeyeSolar.Web.Workers;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using SolarManagement.Integrations.Contracts;
using SolarManagement.SmartSockets.Contracts;

namespace DeyeSolar.Web.Tests;

public sealed class SocketIdleOffTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void OvernightWaitAndOneSpuriousLoadSampleDoNotArm()
    {
        var proof = new SocketIdleProof();
        for (var minute = 0; minute <= 8 * 60; minute++)
            Assert.False(proof.Observe(Sample(minute == 75 ? 11 : 0, Start.AddMinutes(minute)), Start.AddMinutes(minute), Start));
    }

    [Theory]
    [InlineData("outage")][InlineData("stale")][InlineData("duplicate")][InlineData("future")][InlineData("negative")]
    [InlineData("missing")][InlineData("gap")][InlineData("clock")][InlineData("unknown")]
    public void InterruptedEvidenceNeverBecomesFiveMinutesOfZero(string scenario)
    {
        var proof = new SocketIdleProof();
        foreach (var seconds in new[] { 0, 30, 60, 90, 120, 150, 180, 210, 240, 270 })
        {
            var now = Start.AddSeconds(seconds);
            Assert.False(proof.Observe(Sample(seconds < 60 ? 400 : 0, now), now, Start));
        }
        var at = Start.AddSeconds(scenario == "gap" ? 350 : 300);
        var state = scenario switch
        {
            "outage" => Sample(0, at) with { Reachability = Reachability.Offline },
            "stale" => Sample(0, at.AddMinutes(-2)),
            "duplicate" => Sample(0, Start.AddSeconds(270)),
            "future" => Sample(0, at.AddSeconds(1)),
            "negative" => Sample(-1, at),
            "missing" => Sample(0, at) with { CurrentPower = null },
            "unknown" => Sample(0, at) with { Power = SwitchState.Unknown },
            _ => Sample(0, at)
        };
        Assert.False(proof.Observe(state, scenario == "clock" ? Start.AddSeconds(265) : at, Start));
        var after = scenario == "duplicate" ? at.AddSeconds(60) : at.AddSeconds(30);
        Assert.False(proof.Observe(Sample(0, after), after, Start));
    }

    [Fact]
    public void MiddleBandRequiresFiveNewMinutesAndTheAttemptIsConsumedUntilOff()
    {
        var proof = new SocketIdleProof();
        bool Observe(int watts, int second, SwitchState power = SwitchState.On)
        {
            var at = Start.AddSeconds(second);
            return proof.Observe(Sample(watts, at) with { Power = power }, at, Start);
        }
        Assert.False(Observe(100, 0));
        Assert.False(Observe(100, 30));
        for (var t = 60; t < 300; t += 30) Assert.False(Observe(5, t));
        Assert.False(Observe(6, 300));
        for (var t = 330; t < 630; t += 30) Assert.False(Observe(5, t));
        Assert.True(Observe(5, 630));
        for (var t = 660; t <= 1200; t += 30) Assert.False(Observe(t < 800 ? 100 : 0, t));
        Assert.False(Observe(0, 1230, SwitchState.Off));
        Assert.False(Observe(100, 1260));
        Assert.False(Observe(100, 1290));
        for (var t = 1320; t < 1620; t += 30) Assert.False(Observe(0, t));
        Assert.True(Observe(0, 1620));
    }

    [Fact]
    public async Task OptInFromDeviceSettingsSendsOneFencedOffForExactSocketAndOnlyAfterLoad()
    {
        await using var f = await Fixture.CreateAsync();
        await f.TicksAsync(0, 100, 100, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
        Assert.Empty(f.Executor.Sends);
        await f.Settings().SetAsync(f.First, true, null, default);
        await f.TicksAsync(400, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
        Assert.Empty(f.Executor.Sends);

        await f.TicksAsync(740, 2000, 1900, 0, 1, 0, 5, 0, 0, 0, 0, 2, 0);
        Assert.Empty(f.Executor.Sends);
        await f.TicksAsync(1100, 4, 4, 4);
        var sent = Assert.Single(f.Executor.Sends);
        Assert.Equal("selected", sent.Device);
        Assert.False(sent.DesiredOn);
        await using var db = f.Factory.CreateDbContext();
        var report = await db.ActivityEvents.SingleAsync(e => e.ReasonCode == "idle_off_requested");
        Assert.Equal(f.First.ToString("D"), report.DeviceId);
        Assert.Equal("command.automation", report.Kind);
        Assert.Equal("acknowledged", (await db.IntegrationCommands.SingleAsync()).Status);
    }

    [Theory]
    [InlineData("disabled")][InlineData("source")][InlineData("rule")][InlineData("manual")][InlineData("no-time")]
    public async Task InterruptedRealGatewayCycleCannotReuseEarlierProof(string change)
    {
        await using var f = await Fixture.CreateAsync();
        await f.Settings().SetAsync(f.First, true, null, default);
        await f.TicksAsync(0, 2000, 1900, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
        if (change == "manual")
            await f.Gateway.SetPowerForUserAsync(f.First.ToString("D"), SwitchState.On, "owner", _ => Task.CompletedTask, default);
        else if (change == "no-time") f.Executor.WithoutTimestamp = true;
        else
        {
            await using var db = f.Factory.CreateDbContext();
            var binding = await db.IntegrationDeviceBindings.SingleAsync(b => b.Id == f.First);
            if (change == "disabled") binding.Enabled = false;
            else if (change == "rule") db.TriggerRules.Add(new TriggerRule { Name = "Do not fight", EntityId = f.First.ToString("D"), Enabled = true });
            else
            {
                var integration = await db.IntegrationInstances.SingleAsync(i => i.Id == binding.InstanceId);
                integration.Generation++;
            }
            await db.SaveChangesAsync();
        }
        await f.TicksAsync(360, 0, 0, 0, 0, 0, 0, 0);
        Assert.DoesNotContain(f.Executor.Sends, command => !command.DesiredOn);
    }

    [Theory]
    [InlineData("load-resumes")][InlineData("rule")][InlineData("disabled-setting")]
    public async Task RechecksPhysicalPowerAndConflictsAfterIntentBeforeRemoteSend(string change)
    {
        await using var f = await Fixture.CreateAsync();
        await f.Settings().SetAsync(f.First, true, null, default);
        await f.TicksAsync(0, 2000, 1900, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
        var incomingRead = 0;
        f.Executor.BeforeSelectedRead = async () =>
        {
            if (++incomingRead != 2) return;
            if (change == "load-resumes") { f.Executor.Power = 2400; return; }
            await using var db = f.Factory.CreateDbContext();
            if (change == "rule")
                db.TriggerRules.Add(new TriggerRule { Name = "Added just before dispatch", EntityId = f.First.ToString("D"), Enabled = true });
            else
            {
                var saved = await SocketIdleOffSettings.ReadAsync(db, f.First, default);
                await f.Settings().SetAsync(f.First, false, saved!.Revision, default);
            }
            await db.SaveChangesAsync();
        };
        await f.TicksAsync(360, 0);
        Assert.Empty(f.Executor.Sends);
        await using var verify = f.Factory.CreateDbContext();
        Assert.Equal("condition_changed", (await verify.IntegrationCommands.SingleAsync()).ErrorCode);
    }

    [Theory]
    [InlineData("Rejected")][InlineData("Uncertain")]
    public async Task NoAutomaticRetryAfterRejectedOrUncertainCommand(string status)
    {
        await using var f = await Fixture.CreateAsync();
        await f.Settings().SetAsync(f.First, true, null, default);
        f.Executor.Result = status;
        await f.TicksAsync(0, 1400, 1600, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
        await f.TicksAsync(390, 2000, 2000, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
        Assert.Single(f.Executor.Sends);
    }

    [Fact]
    public async Task ReadOnlyUserAndAlienSocketCannotBeEnabledAndStaleEditCannotWin()
    {
        await using var f = await Fixture.CreateAsync();
        await Assert.ThrowsAsync<InstallationAccessException>(() => f.Settings("Viewer").SetAsync(f.First, true, null, default));
        await Assert.ThrowsAsync<ArgumentException>(() => f.Settings().SetAsync(f.Foreign, true, null, default));
        await f.Settings().SetAsync(f.Second, true, null, default);
        await using var db = f.Factory.CreateDbContext();
        var setting = await SocketIdleOffSettings.ReadAsync(db, f.Second, default);
        Assert.NotNull(setting);
        Assert.Null(await SocketIdleOffSettings.ReadAsync(db, f.First, default));
        await Assert.ThrowsAsync<ArgumentException>(() => f.Settings().SetAsync(f.Second, false, null, default));
        await f.Settings().SetAsync(f.Second, false, setting.Revision, default);
        Assert.Empty(f.Executor.Sends);
    }

    private static SocketState Sample(int watts, DateTimeOffset now) =>
        new(new(Guid.Empty), SwitchState.On, Reachability.Online, new(watts), now, now) { PowerObservedAt = now };

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = Start;
        public override DateTimeOffset GetUtcNow() => Now;
    }
    private sealed record Dispatch(string Device, bool DesiredOn);
    private sealed class Executor(Clock clock) : IIntegrationRuntimeExecutor
    {
        public List<Dispatch> Sends { get; } = [];
        public int Power { get; set; }
        public string Result { get; set; } = "Acknowledged";
        public bool WithoutTimestamp { get; set; }
        public Func<Task>? BeforeSelectedRead { get; set; }

        public async Task<JsonElement> InvokeAsync(IntegrationSession session, string method, JsonElement parameters, CancellationToken ct)
        {
            var device = parameters.GetProperty("remoteId").GetString()!;
            if (method == "socket.read")
            {
                if (device == "selected" && BeforeSelectedRead is { } before) await before();
                return IntegrationJson.Element(new ProviderSocketTelemetry(device, "0", true, true, Power,
                    clock.Now, clock.Now) { PowerObservedAt = WithoutTimestamp ? null : clock.Now });
            }
            if (method != "socket.set") throw new InvalidOperationException("Unexpected test gateway operation.");
            Sends.Add(new(device, parameters.GetProperty("isOn").GetBoolean()));
            return IntegrationJson.Element(new ProviderSocketCommandResult(parameters.GetProperty("commandId").GetString()!, Result));
        }
        public Task StopAsync(Guid instanceId, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class TestAuthorizer(string role) : IInstallationAccessAuthorizer
    {
        public Task<InstallationMembership> CheckAsync(ClaimsPrincipal actor, string installation,
            InstallationPermission permission, CancellationToken ct = default)
        {
            if (!InstallationPermissionPolicy.Allows(role, permission)) throw new InstallationAccessException("Denied.");
            return Task.FromResult(new InstallationMembership { InstallationId = installation, UserId = "owner", Role = role });
        }
    }

    private sealed class Fixture : IAsyncDisposable
    {
        public Guid First { get; } = Guid.NewGuid();
        public Guid Second { get; } = Guid.NewGuid();
        public Guid Foreign { get; } = Guid.NewGuid();
        private readonly SqliteConnection _connection = new("Data Source=:memory:");
        private readonly Clock _clock = new();
        public TenantDbContextFactory Factory { get; private set; } = null!;
        public DynamicSocketGateway Gateway { get; private set; } = null!;
        private SocketIdleOffWorker _worker = null!;
        public Executor Executor { get; private set; } = null!;

        public SocketIdleOffSettings Settings(string role = "Owner")
        {
            var installation = new CurrentInstallation();
            installation.BindOnce("a");
            var security = new InteractiveSecurityContext(new TestAuthorizer(role), installation, new HttpContextAccessor());
            security.BindOnce(new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "owner")], "fixture")));
            return new(Factory, security, _clock);
        }
        public async Task TicksAsync(int start, params int[] power)
        {
            for (var i = 0; i < power.Length; i++)
            {
                _clock.Now = Start.AddSeconds(start + i * 30);
                Executor.Power = power[i];
                var batch = await Gateway.RefreshForAutomationAsync(default);
                await _worker.EvaluateAsync(batch.Observations, default);
            }
        }
        public static async Task<Fixture> CreateAsync()
        {
            var f = new Fixture();
            await f._connection.OpenAsync();
            f._connection.CreateCollation("Latin1_General_100_BIN2", string.CompareOrdinal);
            var options = new DbContextOptionsBuilder<DeyeSolarDbContext>().UseSqlite(f._connection).Options;
            f.Factory = new(options, "a");
            await using (var db = new DeyeSolarDbContext(options))
            {
                await db.Database.EnsureCreatedAsync();
                db.Installations.AddRange(new Installation { Id = "a" }, new Installation { Id = "b" });
                await db.SaveChangesAsync();
            }
            foreach (var site in new[] { ("a", f.First, f.Second), ("b", f.Foreign, Guid.NewGuid()) })
            {
                await using var db = new DeyeSolarDbContext(options, site.Item1);
                var instance = new IntegrationInstanceEntity { Id = Guid.NewGuid(), State = "enabled", ProviderId = "synthetic.socket" };
                db.IntegrationInstances.Add(instance);
                db.IntegrationConfigurations.Add(new IntegrationConfigurationEntity { InstanceId = instance.Id, Revision = 1 });
                foreach (var device in new[] { (site.Item2, "selected"), (site.Item3, "neighbor") })
                    db.IntegrationDeviceBindings.Add(new IntegrationDeviceBindingEntity
                    {
                        Id = device.Item1, InstanceId = instance.Id, RemoteId = device.Item2, Channel = "0", Kind = "socket",
                        Name = device.Item2, MetadataJson = "{\"capabilities\":{\"canSwitch\":true,\"canMeasurePower\":true}}"
                    });
                await db.SaveChangesAsync();
            }
            f.Executor = new(f._clock);
            f.Gateway = new(new IntegrationRegistry(f.Factory, new IntegrationSecretStore(new EphemeralDataProtectionProvider())),
                f.Executor, f.Factory, f._clock);
            f._worker = new(f.Factory, f.Gateway, f._clock, NullLogger<SocketIdleOffWorker>.Instance);
            return f;
        }
        public ValueTask DisposeAsync() => _connection.DisposeAsync();
    }
}
