using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using SolarManagement.Http;
using SolarManagement.Integrations.Contracts;
using SolarManagement.Integrations.WorkerSdk;

namespace SolarManagement.Providers.AudiCharger;

public sealed class AudiChargerProvider : IIntegrationWorkerProvider
{
    public const string ProviderId = "audi.charger";
    public static IReadOnlyList<string> Operations { get; } = ["test", "discover", "socket.inventory", "socket.read", "socket.refresh", "socket.set"];
    public int MinimumOperationTimeoutSeconds => 110;
    private const string SocketPath = "/run/smartsolar-audi/bridge.sock";
    private readonly HttpClient _http;
    private readonly TimeProvider _clock;
    private readonly string _key;

    public AudiChargerProvider(WorkerConfiguration configuration, HttpClient? http = null, TimeProvider? clock = null)
    {
        _key = configuration.Configuration.Secrets.GetValueOrDefault("bridgeKey") ?? "";
        if (_key.Length is < 43 or > 128 || !_key.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
            throw new ArgumentException("A valid local Audi bridge key is required.");
        _clock = clock ?? TimeProvider.System;
        _http = http ?? new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            ConnectCallback = ConnectAsync,
        }) { Timeout = TimeSpan.FromSeconds(100) };
    }

    private static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext _, CancellationToken ct)
    {
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(SocketPath), ct);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch { socket.Dispose(); throw; }
    }

    public async Task<JsonElement> InvokeAsync(string method, JsonElement parameters, CancellationToken ct)
    {
        var state = await CallAsync<BridgeState>(HttpMethod.Get, "/state", null, ct);
        var telemetry = Normalize(state, _clock.GetUtcNow());
        if (method == "test")
            return IntegrationJson.Element(new IntegrationTestResult(true, "connected", "Local Audi bridge verified.", telemetry.RemoteId));
        if (method == "discover")
            return IntegrationJson.Element(new[] { new IntegrationDiscoveredDevice(telemetry.RemoteId, null, "socket",
                "Audi Charger", telemetry.RemoteId, IntegrationJson.Element(new { capabilities = new { canSwitch = true, canMeasurePower = true } })) });
        if (method == "socket.inventory") return IntegrationJson.Element(new[] { telemetry });

        if (parameters.GetProperty("remoteId").GetString() != telemetry.RemoteId
            || (parameters.TryGetProperty("channel", out var channel) && channel.ValueKind != JsonValueKind.Null && channel.GetString() != ""))
            throw new InvalidOperationException("The selected Audi is no longer bound to this bridge.");
        if (method == "socket.read") return IntegrationJson.Element(telemetry);
        if (method == "socket.refresh")
        {
            var refreshed = await CallAsync<BridgeState>(HttpMethod.Post, "/refresh", new { deviceId = telemetry.RemoteId }, ct);
            var reading = Normalize(refreshed, _clock.GetUtcNow());
            if (reading.RemoteId != telemetry.RemoteId)
                throw new InvalidDataException("Audi bridge identity changed while refreshing.");
            return IntegrationJson.Element(reading);
        }
        if (method != "socket.set") throw new InvalidOperationException("Unsupported Audi charger operation.");
        if (!Guid.TryParseExact(parameters.GetProperty("commandId").GetString(), "D", out var id) || id == Guid.Empty)
            throw new ArgumentException("A valid command ID is required.");
        var on = parameters.GetProperty("isOn").GetBoolean();
        if (telemetry.Online != true || telemetry.IsOn is null || state.PluggedIn != true)
            return IntegrationJson.Element(new ProviderSocketCommandResult(id.ToString("D"), "Rejected"));
        if (telemetry.IsOn == on)
            return IntegrationJson.Element(new ProviderSocketCommandResult(id.ToString("D"), "Acknowledged", ObservedState: telemetry));
        if (on && (state.BatteryPercent is not { } battery || state.TargetPercent is not { } target || battery >= target))
            return IntegrationJson.Element(new ProviderSocketCommandResult(id.ToString("D"), "Rejected"));

        var result = await CallAsync<BridgeResult>(HttpMethod.Post, on ? "/start" : "/stop",
            new { commandId = id.ToString("D"), deviceId = telemetry.RemoteId }, ct);
        var observed = result.State is null ? null : Normalize(result.State, _clock.GetUtcNow());
        var status = result.Status switch
        {
            "confirmed" when observed?.RemoteId == telemetry.RemoteId && observed.IsOn == on => "Acknowledged",
            "rejected" => "Rejected",
            _ => "Uncertain"
        };
        return IntegrationJson.Element(new ProviderSocketCommandResult(id.ToString("D"), status, ObservedState: observed));
    }

    private async Task<T> CallAsync<T>(HttpMethod method, string path, object? body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, "http://localhost" + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _key);
        if (body is not null) request.Content = JsonContent.Create(body);
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.StatusCode != HttpStatusCode.OK)
            throw new InvalidOperationException("The local Audi bridge is unavailable or refused the request.");
        var bytes = await BoundedHttpContent.ReadBytesAsync(response.Content, 16384, ct);
        return JsonSerializer.Deserialize<T>(bytes, IntegrationJson.Options)
            ?? throw new InvalidDataException("Audi bridge response is invalid.");
    }

    public static ProviderSocketTelemetry Normalize(BridgeState state, DateTimeOffset now)
    {
        if (!Guid.TryParseExact(state.DeviceId, "D", out var id) || id == Guid.Empty)
            throw new InvalidDataException("Invalid Audi bridge identity.");
        var fresh = state.Online != false && state.ObservedAt is { } time && time <= now && now - time <= TimeSpan.FromMinutes(8);
        var watts = state.PowerWatts is >= 0 and <= 100_000 ? state.PowerWatts : null;
        bool? charging = (fresh, state.PluggedIn, state.Charging, watts) switch
        {
            (true, true, true, > 0) => true,
            (true, _, false, 0) => false,
            _ => null
        };
        return new(id.ToString("D"), null, charging, state.Online ?? charging.HasValue, fresh ? watts : null,
            fresh ? state.ObservedAt : null, now)
        {
            // The aggregate car timestamp is not an exact timestamp for a watts sample.
            OperatingProfile = "electric_vehicle_charging",
            OperationalErrorObservedAt = fresh && state.ErrorCode == "audi_charging_error" ? state.ObservedAt : null,
            OperationalErrorCode = fresh && state.ErrorCode == "audi_charging_error" ? state.ErrorCode : null,
            PowerObservedAt = null
        };
    }

    public ValueTask DisposeAsync() { _http.Dispose(); return ValueTask.CompletedTask; }
    public sealed record BridgeState(string DeviceId, bool? PluggedIn, bool? Charging, int? PowerWatts,
        int? BatteryPercent, int? TargetPercent, DateTimeOffset? ObservedAt, bool? Online = null, string? ErrorCode = null);
    private sealed record BridgeResult(string Status, BridgeState? State);
}
