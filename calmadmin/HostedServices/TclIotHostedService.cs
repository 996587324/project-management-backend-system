using Interface;
using Service;

namespace calmadmin.HostedServices;

public sealed class TclIotHostedService(IServiceScopeFactory factory, IConfiguration configuration,
    ILogger<TclIotHostedService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var concurrency = Math.Clamp(configuration.GetValue("EdgeGateway:TclIotConcurrency", 8), 1, 64);
        while (!stoppingToken.IsCancellationRequested)
        {
            var delayMs = 500;
            try
            {
                using var scope = factory.CreateScope();
                if (await scope.ServiceProvider.GetRequiredService<IEdgeGatewayFeatureService>().IsEnabledAsync())
                {
                    var ids = await scope.ServiceProvider.GetRequiredService<TclIotService>().DueAsync(concurrency);
                    await Parallel.ForEachAsync(ids, new ParallelOptions { MaxDegreeOfParallelism = concurrency, CancellationToken = stoppingToken }, async (id, token) =>
                    {
                        try
                        {
                            using var deviceScope = factory.CreateScope();
                            await deviceScope.ServiceProvider.GetRequiredService<TclIotService>().PollAsync(id, false, token);
                        }
                        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
                        catch { logger.LogWarning("TCL IoT device {DeviceId} collection deferred; inspect device status", id); }
                    });
                    // 满批时继续消费到期设备，空闲时保持原检查频率。
                    if (ids.Count == concurrency) delayMs = 50;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch { logger.LogWarning("TCL IoT scheduler unavailable; retrying"); }
            try { await Task.Delay(delayMs, stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }
}
