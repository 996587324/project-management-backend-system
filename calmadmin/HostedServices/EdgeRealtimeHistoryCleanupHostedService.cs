using Service;
using SqlSugar;
namespace calmadmin.HostedServices;

public sealed class EdgeRealtimeHistoryCleanupHostedService(SqlSugarScope scope, ILogger<EdgeRealtimeHistoryCleanupHostedService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try { using var db = scope.GetConnection("calmadmin").CopyNew(); await EdgeRealtimeReceiveHistory.CleanupAsync(db, DateTime.UtcNow); } catch (Exception e) { logger.LogWarning(e, "每日接收历史清理失败，将重试"); }
            try { await Task.Delay(TimeSpan.FromMinutes(5), stoppingToken); } catch (OperationCanceledException) { break; }
        }
    }
}
