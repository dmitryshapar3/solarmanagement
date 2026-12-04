using SolarManagement.Integrations.WorkerSdk;
using SolarManagement.Providers.AudiCharger;

await IntegrationWorkerHost.RunAsync(AudiChargerProvider.ProviderId, AudiChargerProvider.Operations,
    configuration => new AudiChargerProvider(configuration));
