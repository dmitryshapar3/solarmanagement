using System.Text.Json;
using System.Text.Json.Serialization;

namespace SolarManagement.Integrations.Contracts;

public sealed record ProviderPackageIdentity(string ProviderId, string PackageVersion, string PackageDigest);
public sealed record IntegrationSelectOption(string Value, string Label);
public sealed record IntegrationFieldDescriptor(string Key, string Kind, string Label, bool Required,
    JsonElement? DefaultValue = null, decimal? Minimum = null, decimal? Maximum = null,
    IReadOnlyList<IntegrationSelectOption>? Options = null, bool Secret = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IntegrationUiCondition? ActiveWhen = null);
public sealed record IntegrationProviderDescriptor(string ProviderId, string PackageVersion, string PackageDigest,
    string DescriptorDigest, string DisplayName, int UiContractVersion, int ConfigurationVersion,
    IReadOnlyList<string> RequiredUiFeatures, IReadOnlyList<IntegrationFieldDescriptor> Fields,
    IReadOnlyList<string> Actions,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IntegrationUiLayout? UiLayout = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IntegrationOAuthDefinition? OAuthDefinition = null);
public sealed record IntegrationUiCondition(string Field, string Operator, JsonElement? Value = null);
public sealed record IntegrationUiGroup(string Id, string Title, string? Instructions,
    IReadOnlyList<string> FieldKeys, IReadOnlyList<string> Actions, IntegrationUiCondition? ActiveWhen = null);
public sealed record IntegrationUiStep(string Id, string Title, string? Instructions, IReadOnlyList<IntegrationUiGroup> Groups);
public sealed record IntegrationUiLayout(int Version, IReadOnlyList<IntegrationUiStep> Steps);
public sealed record IntegrationOAuthDefinition(IReadOnlyList<string> SecretFieldKeys);
public interface IIntegrationProviderCatalog
{
    Task<IReadOnlyList<IntegrationProviderDescriptor>> GetProvidersAsync(CancellationToken ct);
    Task<IntegrationProviderDescriptor> GetAsync(string providerId, string? packageVersion, CancellationToken ct);
    async Task<IReadOnlyList<IntegrationProviderDescriptor>> GetVersionsAsync(string providerId, CancellationToken ct)
        => (await GetProvidersAsync(ct)).Where(provider => provider.ProviderId == providerId).ToArray();
}
public sealed record IntegrationDraftConfiguration(JsonElement Values, IReadOnlyDictionary<string, string> Secrets);
public sealed record IntegrationTestResult(bool Success, string Code, string Message, string? AccountIdentity = null);
public sealed record IntegrationDiscoveryQuery(string? ParentId = null);
public sealed record IntegrationDiscoveredDevice(string RemoteId, string? Channel, string Kind, string Name,
    string? AccountIdentity, JsonElement? Metadata = null);
public interface IIntegrationSetupExecutor
{
    Task<IntegrationTestResult> TestAsync(ProviderPackageIdentity package, IntegrationDraftConfiguration draft, CancellationToken ct);
    Task<IReadOnlyList<IntegrationDiscoveredDevice>> DiscoverAsync(ProviderPackageIdentity package,
        IntegrationDraftConfiguration draft, IntegrationDiscoveryQuery query, CancellationToken ct);
    Task<IntegrationOAuthBeginResult> BeginAuthorizationAsync(ProviderPackageIdentity package, IntegrationDraftConfiguration draft,
        IntegrationOAuthBeginRequest request, CancellationToken ct) => throw new NotSupportedException("OAuth is not supported by this executor.");
    Task<IntegrationOAuthCompleteResult> CompleteAuthorizationAsync(ProviderPackageIdentity package, IntegrationDraftConfiguration draft,
        IntegrationOAuthCompleteRequest request, CancellationToken ct) => throw new NotSupportedException("OAuth is not supported by this executor.");
}
public sealed record IntegrationOAuthBeginRequest(string RedirectUri, string State, string CodeChallenge, string CodeChallengeMethod = "S256");
public sealed record IntegrationOAuthBeginResult(string AuthorizationUrl);
public sealed record IntegrationOAuthCompleteRequest(string Code, string RedirectUri, string CodeVerifier);
public sealed record IntegrationOAuthCompleteResult(bool Success, JsonElement PublicValues,
    IReadOnlyDictionary<string, string> SecretValues, string? AccountIdentity = null);
public sealed record IntegrationSession(string InstallationId, Guid InstanceId, ProviderPackageIdentity Package,
    long ConfigurationRevision, long Generation, IntegrationDraftConfiguration Configuration);
public interface IIntegrationRuntimeExecutor
{
    Task<JsonElement> InvokeAsync(IntegrationSession session, string method, JsonElement parameters, CancellationToken ct);
    Task StopAsync(Guid instanceId, CancellationToken ct);
    // This releases local eviction bookkeeping after a durable uncertain close; it does not cancel a remote operation.
    Task ReleaseCommandTrackingAsync(Guid instanceId, Guid commandId, CancellationToken ct) => Task.CompletedTask;
}
public enum ProviderMeasurementQuality { Good, Missing, Invalid }
public sealed record ProviderMeasurement(decimal? Value, DateTimeOffset? ObservedAt, ProviderMeasurementQuality Quality);
public sealed record ProviderInverterTelemetry(string RemoteId, DateTimeOffset ReceivedAt, string SolarBasis,
    ProviderMeasurement BatterySoc, ProviderMeasurement BatteryPower, ProviderMeasurement BatteryTemperature,
    ProviderMeasurement BatteryVoltage, ProviderMeasurement BatteryCurrent, ProviderMeasurement SolarPower,
    ProviderMeasurement GridPower, ProviderMeasurement LoadPower);
public sealed record ProviderSocketTelemetry(string RemoteId, string? Channel, bool? IsOn, bool? Online,
    int? CurrentPowerWatts, DateTimeOffset? ObservedAt, DateTimeOffset ReceivedAt)
{
    // This must timestamp the exact watt sample. Never copy a switch timestamp, last-seen or receive time.
    public DateTimeOffset? PowerObservedAt { get; init; }
    public string? OperationalErrorCode { get; init; }
    public string? OperatingProfile { get; init; }
    // Time of explicit device-fault evidence, separate from the watt/switch sample.
    public DateTimeOffset? OperationalErrorObservedAt { get; init; }
}
public sealed record ProviderSocketCommandResult(string CommandId, string Status, string? OperationToken = null,
    ProviderSocketTelemetry? ObservedState = null);
public sealed record ProviderGridSample(DateTimeOffset ObservedAt, int PowerWatts);
public sealed record ProviderGridHistory(string RemoteId, IReadOnlyList<ProviderGridSample> Samples,
    string? ContinuationToken, bool IsComplete);
public sealed record ProviderPvSample(DateTimeOffset ObservedAt, int PowerWatts);
public sealed record ProviderPvHistory(string RemoteId, IReadOnlyList<ProviderPvSample> PvSamples, bool IsComplete);
public sealed record WorkerConfiguration(string ProviderId, Guid InstanceId, long ConfigurationRevision,
    long Generation, IntegrationDraftConfiguration Configuration, IReadOnlyList<string> AllowedOrigins,
    int MaximumOperationTimeoutSeconds = 300);
public sealed record WorkerHandshake(int WireVersion, string ProviderId, IReadOnlyList<string> Operations);
public sealed record IntegrationPackageManifest(string ProviderId, string PackageVersion, string PublisherId,
    int WireVersion, string RuntimeIdentifier, string EntryPoint, IReadOnlyDictionary<string, string> Files,
    IReadOnlyList<string> AllowedOrigins, IntegrationProviderDescriptor Descriptor);
public sealed record IntegrationPackageInstallRequest(string ArchivePath, string ExpectedSha256);
public sealed record IntegrationInstalledPackage(ProviderPackageIdentity Identity, string ArtifactPath,
    IntegrationPackageManifest Manifest, DateTimeOffset InstalledAt);
public interface IIntegrationPackageManager
{
    Task<IntegrationInstalledPackage> InstallAsync(IntegrationPackageInstallRequest request, CancellationToken ct);
    Task<IntegrationInstalledPackage> ResolveAsync(ProviderPackageIdentity identity, CancellationToken ct);
    Task ApproveOriginAsync(string origin, CancellationToken ct) => throw new NotSupportedException("Dynamic origin approval is unavailable.");
}
public interface IIntegrationOriginPolicyStore
{
    Task<IReadOnlyList<string>> LoadAsync(CancellationToken ct);
    Task SaveAsync(IReadOnlyList<string> origins, CancellationToken ct);
}
public static class IntegrationJson
{
    public static JsonSerializerOptions Options { get; } = new(JsonSerializerDefaults.Web);
    public static JsonElement Element<T>(T value) => JsonSerializer.SerializeToElement(value, Options);
}
