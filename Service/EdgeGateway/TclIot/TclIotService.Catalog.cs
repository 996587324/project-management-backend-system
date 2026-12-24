using System.Text.Json;
using Model.EdgeGateway;
using SqlSugar;

namespace Service;

public sealed partial class TclIotService
{
    // 中国标准时间 02:00。持久化截止时间，错过窗口后启动即可补做。
    public static DateTime NextCatalogUtc(DateTime utc)
    {
        var next = utc.Date.AddHours(18);
        return next > utc ? next : next.AddDays(1);
    }

    public async Task<List<int>> DueCatalogAsync()
    {
        using var db = Db;
        var now = DateTime.UtcNow;
        return await db.Queryable<TclIotDevice>().InnerJoin<TclIotConnection>((d, c) => d.ConnectionId == c.Id)
            .Where((d, c) => c.Enabled && c.AuthStatus != "Expired" && d.NextCatalogAtUtc <= now &&
                (d.Enabled || d.LastCatalogAtUtc == null || d.CatalogError != null) &&
                (d.CatalogLeaseUntilUtc == null || d.CatalogLeaseUntilUtc < now))
            .OrderBy((d, c) => d.NextCatalogAtUtc).Take(8).Select((d, c) => d.Id).ToListAsync();
    }

    public async Task<int> QueueCatalogAsync(int[] ids)
    {
        if (ids.Length is < 1 or > 500) throw new ArgumentException("请选择 1 到 500 台设备");
        using var db = Db;
        return await db.Ado.ExecuteCommandAsync("""
            UPDATE d SET NextCatalogAtUtc=GETUTCDATE()
            FROM EdgeTclIotDevice d JOIN EdgeTclIotConnection c ON c.Id=d.ConnectionId
            WHERE d.Id IN (@ids) AND d.Enabled=1 AND c.Enabled=1 AND c.AuthStatus<>'Expired'
              AND (d.CatalogLeaseUntilUtc IS NULL OR d.CatalogLeaseUntilUtc<GETUTCDATE())
            """, new { ids });
    }

    public async Task<List<TclIotCatalogChange>> CatalogChangesAsync(int id)
    {
        using var db = Db;
        return await db.Queryable<TclIotCatalogChange>().Where(x => x.DeviceId == id)
            .OrderByDescending(x => x.Id).Take(30).ToListAsync();
    }

    public async Task<List<TclIotParameter>> SyncParametersAsync(int id, CancellationToken cancellationToken, bool scheduled = false)
    {
        using var db = Db;
        var device = await DeviceAsync(id);
        var now = DateTime.UtcNow;
        var lease = now.AddMinutes(4);
        lease = lease.AddTicks(-(lease.Ticks % TimeSpan.TicksPerSecond));
        var acquired = await db.Ado.ExecuteCommandAsync("""
            UPDATE EdgeTclIotDevice SET CatalogLeaseUntilUtc=@lease
            WHERE Id=@id AND Version=@version AND (CatalogLeaseUntilUtc IS NULL OR CatalogLeaseUntilUtc<@now)
              AND (@automatic=0 OR NextCatalogAtUtc<=@now)
            """, new { id, device.Version, lease, now, automatic = scheduled ? 1 : 0 });
        if (acquired != 1) throw new InvalidOperationException("目录正在同步或已更新，请刷新后重试");
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromMinutes(3));
            var incoming = await FetchCatalogAsync(device, timeout.Token);
            var fields = Parameters(device);
            var old = fields.ToDictionary(x => x.ParamMark, StringComparer.Ordinal);
            var marks = incoming.Select(x => x.ParamMark).ToHashSet(StringComparer.Ordinal);
            var added = incoming.Where(x => !old.ContainsKey(x.ParamMark)).ToArray();
            var removed = fields.Where(x => !x.Missing && !marks.Contains(x.ParamMark)).Select(x => x.ParamMark).ToArray();
            var restored = fields.Where(x => x.Missing && marks.Contains(x.ParamMark)).Select(x => x.ParamMark).ToArray();
            foreach (var field in fields) field.Missing = !marks.Contains(field.ParamMark);
            fields.AddRange(added);
            ValidateParameters(fields);
            var changed = added.Length + removed.Length + restored.Length > 0;
            var completed = DateTime.UtcNow;
            var tx = await db.Ado.UseTranAsync(async () =>
            {
                var affected = await db.Ado.ExecuteCommandAsync("""
                    UPDATE EdgeTclIotDevice SET LastCatalogAtUtc=@completed,NextCatalogAtUtc=@next,
                      CatalogError=NULL,CatalogLeaseUntilUtc=NULL,Version=Version+@increment,
                      ParametersJson=CASE WHEN @increment=1 THEN @json ELSE ParametersJson END
                    WHERE Id=@id AND Version=@version AND CatalogLeaseUntilUtc=@lease AND CatalogLeaseUntilUtc>@completed
                    """, new { id, device.Version, lease, completed, next = NextCatalogUtc(completed),
                        increment = changed ? 1 : 0, json = changed ? JsonSerializer.Serialize(fields) : "[]" });
                if (affected != 1) throw new InvalidOperationException("设备已编辑或租约过期");
                if (changed)
                    await db.Insertable(new TclIotCatalogChange
                    {
                        DeviceId = id, AtUtc = completed,
                        Added = JsonSerializer.Serialize(added.Select(x => x.ParamMark)),
                        Removed = JsonSerializer.Serialize(removed), Restored = JsonSerializer.Serialize(restored)
                    }).ExecuteCommandAsync();
            });
            if (!tx.IsSuccess) throw tx.ErrorException ?? new InvalidOperationException("目录保存失败");
            return fields;
        }
        catch (Exception ex)
        {
            var error = ex is TclIotAuthenticationException ? "认证失效，等待认证恢复" :
                ex is OperationCanceledException ? "同步超时或中断" : "同步失败，请检查连接、设备标识或参数目录";
            await db.Ado.ExecuteCommandAsync("""
                UPDATE EdgeTclIotDevice SET CatalogLeaseUntilUtc=NULL,NextCatalogAtUtc=@retry,CatalogError=@error
                WHERE Id=@id AND CatalogLeaseUntilUtc=@lease
                """, new { id, lease, retry = DateTime.UtcNow.AddMinutes(15), error });
            throw;
        }
    }
}
