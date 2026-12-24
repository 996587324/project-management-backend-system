using Interface;
using Service;

namespace calmadmin.HostedServices;

public sealed class TclIotCatalogHostedService(IServiceScopeFactory factory, ILogger<TclIotCatalogHostedService> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var delay = 5;
            try
            {
                using var scope = factory.CreateScope();
                if (await scope.ServiceProvider.GetRequiredService<IEdgeGatewayFeatureService>().IsEnabledAsync())
                {
                    var service = scope.ServiceProvider.GetRequiredService<TclIotService>();
                    var ids = await service.DueCatalogAsync();
                    foreach (var id in ids)
                    {
                        stoppingToken.ThrowIfCancellationRequested();
                        try { await service.SyncParametersAsync(id, stoppingToken, scheduled: true); }
                        catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                        {
                            logger.LogWarning("TCL IoT device {DeviceId} catalog sync deferred ({Type})", id, ex.GetType().Name);
                        }
                    }
                    if (ids.Count == 8) delay = 1;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { logger.LogWarning("TCL IoT catalog scheduler unavailable ({Type})", ex.GetType().Name); }
            await Task.Delay(TimeSpan.FromSeconds(delay), stoppingToken);
        }
    }
}
