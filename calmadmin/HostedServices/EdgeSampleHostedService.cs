using Interface;
using Service;

namespace calmadmin.HostedServices;

public sealed class EdgeSampleHostedService(IServiceScopeFactory scopes, ILogger<EdgeSampleHostedService> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                using var scope = scopes.CreateScope();
                var services = scope.ServiceProvider;
                var count = await services.GetRequiredService<EdgeSourceRouter>().DrainAsync(
                    services.GetRequiredService<IEdgeDashboardTelemetryProcessor>(),
                    services.GetRequiredService<IEdgeDashboardService>(), token);
                if (count == 0) await Task.Delay(300, token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                logger.LogError(ex, "生产监控样本处理失败，稍后重试");
                await Task.Delay(1000, token);
            }
        }
    }
}
