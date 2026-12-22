using Interface;
using Service;

namespace calmadmin.HostedServices;

public sealed class TclIotAuthHostedService(IServiceScopeFactory factory, ILogger<TclIotAuthHostedService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = factory.CreateScope();
                if (await scope.ServiceProvider.GetRequiredService<IEdgeGatewayFeatureService>().IsEnabledAsync())
                {
                    var service = scope.ServiceProvider.GetRequiredService<TclIotService>();
                    foreach (var id in await service.RefreshDueAsync())
                    {
                        stoppingToken.ThrowIfCancellationRequested();
                        await service.RefreshAuthenticationAsync(id, false, stoppingToken);
                    }
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch { logger.LogWarning("TCL IoT authentication scheduler deferred; inspect connection status"); }
            try { await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }
}
