namespace DeyeSolar.Web.Tenancy;

/// <summary>Separate bounded, low-frequency scheduler; archived downloads do not hold the live polling gate.</summary>
public sealed class TenantHistoryRecoveryWorker(TenantRuntimeRegistry registry, TimeProvider clock,
    ILogger<TenantHistoryRecoveryWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Let startup, leases and current measurements settle before requesting historical data.
        try { await Task.Delay(TimeSpan.FromSeconds(30), clock, stoppingToken); }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var ids = await registry.EnabledInstallationIdsAsync(stoppingToken);
                await Parallel.ForEachAsync(ids, new ParallelOptions { MaxDegreeOfParallelism = 2, CancellationToken = stoppingToken },
                    async (id, ct) =>
                    {
                        try { await (await registry.GetAsync(id, ct)).RunHistoryRecoveryAsync(ct); }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
                        catch (Exception exception) { logger.LogWarning("An installation's recovery cycle is unavailable ({ErrorType}).", exception.GetType().Name); }
                    });
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception exception) { logger.LogWarning("Recovery scheduling failed ({ErrorType}).", exception.GetType().Name); }
            try { await Task.Delay(TimeSpan.FromMinutes(5), clock, stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
        }
    }
}
