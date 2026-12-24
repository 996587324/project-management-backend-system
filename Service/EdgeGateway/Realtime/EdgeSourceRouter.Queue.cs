using Interface;
using Model.EdgeGateway;
using Newtonsoft.Json;
using SqlSugar;

namespace Service;

public sealed partial class EdgeSourceRouter
{
    // 每台设备仅消费最早未完成的样本。故障设备退避时不阻塞其他设备。
    public async Task<int> DrainAsync(IEdgeDashboardTelemetryProcessor stats, IEdgeDashboardService dashboard,
        CancellationToken token)
    {
        using var operation = DatabaseOperationScope.Begin(scope);
        var db = DatabaseOperationScope.GetConnection(scope, "calmadmin");
        var ids = await db.Ado.SqlQueryAsync<long>("""
            SELECT TOP (64) p.Id FROM EdgeDashboardPendingSample p
            WHERE p.DueUtc<=SYSUTCDATETIME() AND NOT EXISTS (
                SELECT 1 FROM EdgeDashboardPendingSample earlier WHERE earlier.PolicyId=p.PolicyId AND earlier.Id<p.Id)
            ORDER BY p.Id
            """);
        List<Exception>? errors = null;
        foreach (var id in ids)
        {
            token.ThrowIfCancellationRequested();
            var tx = await db.Ado.UseTranAsync(async () =>
            {
                var row = await db.Ado.SqlQuerySingleAsync<EdgePendingSample>(
                    "SELECT * FROM EdgeDashboardPendingSample WITH (UPDLOCK,ROWLOCK) WHERE Id=@id AND DueUtc<=SYSUTCDATETIME()", new { id });
                if (row == null || row.Id == 0) return;
                var body = JsonConvert.DeserializeObject<Pending>(row.Payload, new JsonSerializerSettings { DateParseHandling = DateParseHandling.None })
                    ?? throw new InvalidDataException("样本格式错误");
                body.Sample.ReportedData = body.Reported;
                await stats.ProcessAsync(body.Sample, token);
                await dashboard.TrackDeviceCardChangesAsync(body.Sample, token);
                await db.Deleteable<EdgePendingSample>().Where(x => x.Id == id).ExecuteCommandAsync();
            });
            if (!tx.IsSuccess)
            {
                token.ThrowIfCancellationRequested();
                await db.Ado.ExecuteCommandAsync("""
                    UPDATE EdgeDashboardPendingSample SET Failures=Failures+1,
                      DueUtc=DATEADD(second,CASE WHEN Failures<4 THEN 5 ELSE 60 END,SYSUTCDATETIME()) WHERE Id=@id
                    """, new { id });
                (errors ??= []).Add(new InvalidOperationException($"看板样本 {id} 处理失败，保留重试", tx.ErrorException));
            }
        }
        if (errors != null) throw new InvalidOperationException("部分看板样本处理失败，已保留重试", new AggregateException(errors));
        return ids.Count;
    }

    internal static async Task<Dictionary<string, int>> TimeoutsAsync(ISqlSugarClient db)
    {
        var sources = await db.Queryable<EdgeSourcePolicy>().Where(x => x.Active == "TclIot")
            .Select(x => new { x.TenantMark, x.DeviceMark, x.TimeoutSeconds }).ToListAsync();
        return sources.ToDictionary(x => Key(x.TenantMark, x.DeviceMark), x => x.TimeoutSeconds, StringComparer.OrdinalIgnoreCase);
    }
    internal static string Key(string tenant, string device) => tenant + "\u001f" + device;
}
