using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using DeyeSolar.Domain.Services;
using DeyeSolar.Web.Api;
using DeyeSolar.Web.Auth;
using DeyeSolar.Web.Data;
using DeyeSolar.Web.Integrations;
using DeyeSolar.Web.Operations;
using DeyeSolar.Web.Redesign;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SolarManagement.Integrations.Contracts;

namespace DeyeSolar.Web.Tests;

public sealed class SocketEndpointAuthorizationTests
{
    private static readonly Guid OwnDevice = Guid.NewGuid();
    private static readonly Guid ForeignDevice = Guid.NewGuid();

    [Theory]
    [InlineData("anonymous", HttpStatusCode.Unauthorized)]
    [InlineData("viewer", HttpStatusCode.Forbidden)]
    [InlineData("cookie", HttpStatusCode.BadRequest)]
    [InlineData("mixed", HttpStatusCode.BadRequest)]
    [InlineData("foreign", HttpStatusCode.Conflict)]
    public async Task DeniedSocketRoutesNeverReachTheProvider(string scenario, HttpStatusCode expected)
    {
        await using var db = new SqliteConnection("Data Source=:memory:");
        await db.OpenAsync();
        db.CreateCollation("Latin1_General_100_BIN2", string.CompareOrdinal);
        var options = new DbContextOptionsBuilder<DeyeSolarDbContext>().UseSqlite(db).Options;
        await using (var schema = new DeyeSolarDbContext(options)) await schema.Database.EnsureCreatedAsync();
        await SeedDeviceAsync(options, "own", OwnDevice);
        await SeedDeviceAsync(options, "foreign", ForeignDevice);

        var provider = new NoDispatchProvider();
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        var services = builder.Services;
        services.AddHttpContextAccessor();
        services.AddAuthentication()
            .AddScheme<AuthenticationSchemeOptions, FixtureAuthentication>(IdentityConstants.ApplicationScheme, _ => { })
            .AddScheme<AuthenticationSchemeOptions, FixtureAuthentication>(MobileBearerAuthenticationHandler.SchemeName, _ => { });
        services.AddAuthorization();
        services.AddAntiforgery();
        services.AddScoped<CurrentInstallation>();
        services.AddScoped<InteractiveSecurityContext>();
        services.AddSingleton<IInstallationAccessAuthorizer, FixtureRoles>();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(new IntegrationSecretStore(new EphemeralDataProtectionProvider()));
        services.AddScoped<IDbContextFactory<DeyeSolarDbContext>>(p => new TenantFactory(options, p.GetRequiredService<CurrentInstallation>()));
        services.AddScoped<IIntegrationRegistry, IntegrationRegistry>();
        services.AddSingleton<IIntegrationRuntimeExecutor>(provider);
        services.AddScoped<DynamicSocketGateway>();
        services.AddScoped<ManualOverrideService>();
        services.AddSingleton<IntegrationChangeNotifier>();
        // These mapped endpoints are not exercised. Throw if an unexpected test path resolves them.
        services.AddScoped<IntegrationOAuthService>(_ => throw new InvalidOperationException("Unexpected OAuth service."));
        services.AddScoped<IIntegrationProviderCatalog>(_ => throw new InvalidOperationException("Unexpected catalog."));
        services.AddScoped<IntegrationSetupService>(_ => throw new InvalidOperationException("Unexpected setup."));
        services.AddScoped<IIntegrationPackageManager>(_ => throw new InvalidOperationException("Unexpected package manager."));
        services.AddScoped<UserManager<IdentityUser>>(_ => throw new InvalidOperationException("Unexpected identity manager."));
        services.AddScoped(p => new RedesignQueries(p.GetRequiredService<IDbContextFactory<DeyeSolarDbContext>>(), null!, TimeProvider.System,
            p.GetRequiredService<InteractiveSecurityContext>(), new DeviceStatusSnapshot(), null!, null!));

        await using var app = builder.Build();
        app.UseMiddleware<ApiExceptionMiddleware>();
        app.UseRouting();
        app.UseAuthentication();
        app.UseAuthorization();
        // Identity is synthetic, but actual endpoints, role policy, CSRF, tenant registry and EF binding filters are tested.
        app.Use(async (context, next) =>
        {
            if (context.User.Identity?.IsAuthenticated == true)
                context.RequestServices.GetRequiredService<CurrentInstallation>().BindOnce("own");
            await next(context);
        });
        app.UseMiddleware<InstallationPermissionMiddleware>();
        app.MapDynamicIntegrations();
        await app.StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single()) };
        var id = scenario == "foreign" ? ForeignDevice : OwnDevice;
        foreach (var route in new[] { "refresh", "commands" })
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/v2/devices/{id:D}/{route}");
            request.Headers.Add("X-Fixture-Identity", scenario);
            request.Content = route == "commands" ? JsonContent.Create(new { commandId = Guid.NewGuid(), isOn = true }) : JsonContent.Create(new { });
            using var response = await client.SendAsync(request);
            var body = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == expected, $"{route}: expected {expected}, got {response.StatusCode}: {body}");
            if (scenario is "cookie" or "mixed") Assert.Contains("antiforgery", body, StringComparison.Ordinal);
            if (scenario == "foreign") Assert.Contains("operation_conflict", body, StringComparison.Ordinal);
        }
        Assert.Equal(0, provider.Calls);
        await using var check = new DeyeSolarDbContext(options, "foreign");
        Assert.True(await check.IntegrationDeviceBindings.AnyAsync(d => d.Id == ForeignDevice));
        Assert.Empty(await check.IntegrationCommands.ToListAsync());
        await app.StopAsync();
    }

    private static async Task SeedDeviceAsync(DbContextOptions<DeyeSolarDbContext> options, string installation, Guid deviceId)
    {
        await using var global = new DeyeSolarDbContext(options);
        global.Installations.Add(new Installation { Id = installation, CreatedAt = DateTimeOffset.UtcNow });
        await global.SaveChangesAsync();
        await using var db = new DeyeSolarDbContext(options, installation);
        var instanceId = Guid.NewGuid();
        db.IntegrationInstances.Add(new IntegrationInstanceEntity { Id = instanceId, Name = "Fixture", ProviderId = "audi.charger", State = "enabled" });
        db.IntegrationDeviceBindings.Add(new IntegrationDeviceBindingEntity { Id = deviceId, InstanceId = instanceId, Kind = "socket", RemoteId = "fixture-device", Name = "Fixture socket" });
        await db.SaveChangesAsync();
    }

    private sealed class TenantFactory(DbContextOptions<DeyeSolarDbContext> options, CurrentInstallation installation) : IDbContextFactory<DeyeSolarDbContext>
    {
        public DeyeSolarDbContext CreateDbContext() => new(options, installation.Id ?? throw new InvalidOperationException("Missing fixture tenant."));
    }

    private sealed class FixtureRoles : IInstallationAccessAuthorizer
    {
        public Task<InstallationMembership> CheckAsync(ClaimsPrincipal actor, string installationId, InstallationPermission permission, CancellationToken ct = default)
        {
            var role = actor.IsInRole("Viewer") ? "Viewer" : "Owner";
            if (actor.Identity?.IsAuthenticated != true || installationId != "own" || !InstallationPermissionPolicy.Allows(role, permission))
                throw new InstallationAccessException("Fixture operation denied.");
            return Task.FromResult(new InstallationMembership { InstallationId = installationId, Role = role });
        }
    }

    private sealed class FixtureAuthentication(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var requested = Request.Headers["X-Fixture-Identity"].ToString();
            var cookie = Scheme.Name == IdentityConstants.ApplicationScheme;
            if (!(cookie ? requested is "cookie" or "mixed" : requested is "mixed" or "viewer" or "foreign"))
                return Task.FromResult(AuthenticateResult.NoResult());
            var identity = new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "fixture"), new Claim(ClaimTypes.Role, requested == "viewer" ? "Viewer" : "Owner")], Scheme.Name);
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name)));
        }
    }

    private sealed class NoDispatchProvider : IIntegrationRuntimeExecutor
    {
        public int Calls;
        public Task<JsonElement> InvokeAsync(IntegrationSession session, string method, JsonElement parameters, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            throw new InvalidOperationException("A rejected HTTP operation reached the fixture provider.");
        }
        public Task StopAsync(Guid instanceId, CancellationToken ct)
            => throw new InvalidOperationException("An unexpected fixture invalidation occurred.");
    }
}
