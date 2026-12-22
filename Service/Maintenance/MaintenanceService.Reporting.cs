using Model.Maintenance;
using SqlSugar;

namespace Service;

public sealed partial class MaintenanceService
{
    public async Task<object> Overview()
    {
        using var db = Db;
        var counts = await db.Queryable<MaintenanceTarget>()
            .GroupBy(t => new { t.TaskId, t.State })
            .Select(t => new { t.TaskId, t.State, Count = SqlFunc.AggregateCount(t.Id) })
            .ToListAsync();
        return new { ServerUtc = DateTime.UtcNow, Counts = counts };
    }

    public async Task<object> AuditPage(long? taskId, string? operation, int page)
    {
        if (page is < 1 or > 40000000 || operation?.Length > 64)
            throw new ArgumentException("无效的审计查询参数");
        using var db = Db;
        var query = db.Queryable<MaintenanceAudit>();
        if (taskId.HasValue) query = query.Where(a => a.TaskId == taskId.Value);
        if (!string.IsNullOrWhiteSpace(operation)) query = query.Where(a => a.Action == operation);
        RefAsync<int> total = 0;
        var rows = await query.OrderBy(a => a.Id, OrderByType.Desc).ToPageListAsync(page, 50, total);
        return new { Rows = rows, Total = total.Value };
    }
}
