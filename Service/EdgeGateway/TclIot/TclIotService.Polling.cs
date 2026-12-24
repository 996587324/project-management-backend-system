using System.Text.Json;
using Interface;
using Model.EdgeGateway;
using Newtonsoft.Json;
using SqlSugar;

namespace Service;

public sealed partial class TclIotService
{
    public async Task<List<int>> DueAsync(int take)
    {
        using var db = Db;
        var now = DateTime.UtcNow;
        return await db.Queryable<TclIotDevice>().InnerJoin<TclIotConnection>((d, c) => d.ConnectionId == c.Id)
            .Where((d, c) => d.Enabled && c.Enabled && c.AuthStatus != "Expired" && d.NextPollAtUtc <= now &&
                (d.LeaseUntilUtc == null || d.LeaseUntilUtc < now))
            .OrderBy((d, c) => d.NextPollAtUtc).Take(take).Select((d, c) => d.Id).ToListAsync();
    }

    public async Task PollAsync(int id, bool manual, CancellationToken cancellationToken)
    {
        var device = await DeviceAsync(id);
        if (!manual && !device.Enabled) return;
        var parameters = Parameters(device).Where(x => x.Enabled && !x.Missing).ToList();
        if (parameters.Count == 0)
        {
            if (manual) throw new InvalidOperationException("请先同步并选择有效采集参数");
            using var idleDb = Db;
            var next = DateTime.UtcNow.AddSeconds(device.PollIntervalSeconds);
            await idleDb.Updateable<TclIotDevice>().SetColumns(x => new TclIotDevice
                { NextPollAtUtc = next, LastError = "没有有效采集参数，等待目录恢复或重新选择" })
                .Where(x => x.Id == id && x.Version == device.Version).ExecuteCommandAsync();
            return;
        }
        var connection = await ConnectionAsync(device.ConnectionId);
        var owner = Guid.NewGuid().ToString("N");
        var now = DateTime.UtcNow;
        var leaseUntil = now.AddSeconds(90);
        using var db = Db;
        if (await db.Updateable<TclIotDevice>().SetColumns(x => new TclIotDevice
        { LeaseOwner = owner, LeaseUntilUtc = leaseUntil, LastAttemptAtUtc = now })
            .Where(x => x.Id == id && x.Version == device.Version && (x.LeaseUntilUtc == null || x.LeaseUntilUtc < now))
            .ExecuteCommandAsync() != 1) throw new InvalidOperationException("该设备正在采集或配置已变化，请稍后刷新");
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(25));
            var data = await client.ReadAsync(Token(connection), device, "/api/persist/param/data/last", new
            {
                tenantMark = device.TenantMark, deviceModelMark = device.ModelMark, deviceMark = device.DeviceMark,
                deviceId = device.PlatformDeviceId, deviceParams = parameters.Select(x => x.ParamMark).ToArray()
            }, timeout.Token);
            ValidateIdentity(data, "tenantMark", device.TenantMark);
            ValidateIdentity(data, "deviceMark", device.DeviceMark);
            if (data.TryGetProperty("deviceModelMark", out _)) ValidateIdentity(data, "deviceModelMark", device.ModelMark);
            if (!data.TryGetProperty("deviceParams", out var values) || values.ValueKind != JsonValueKind.Array)
                throw new InvalidOperationException("TCL 快照缺少参数数组");
            var byMark = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var value in values.EnumerateArray())
            {
                var mark = value.GetProperty("paramMark").GetString() ?? "";
                if (!byMark.TryAdd(mark, value)) throw new InvalidOperationException("TCL 快照参数重复");
            }
            var decoded = new Dictionary<string, object?>(StringComparer.Ordinal);
            var issues = new List<string>();
            foreach (var parameter in parameters)
            {
                if (!byMark.TryGetValue(parameter.ParamMark, out var value)) { issues.Add(parameter.ParamMark + "：缺失"); continue; }
                try
                {
                    var raw = value.TryGetProperty("paramValue", out var token) && token.ValueKind != JsonValueKind.Null ? token.ToString() : null;
                    decoded[parameter.ParamMark] = TclIotClient.Decode(raw, parameter.ValueType);
                }
                catch (FormatException) { issues.Add(parameter.ParamMark + "：无法按配置类型解析"); }
            }
            if (decoded.Count == 0) throw new InvalidOperationException("没有可解析的采集字段，请检查参数配置");
            await StoreAsync(db, device, connection, owner, decoded, data.GetRawText(), issues, timeout.Token);
            await SetAuthAsync(connection, "Valid");
        }
        catch (Exception exception)
        {
            var authExpired = exception is TclIotAuthenticationException;
            if (authExpired) await SetAuthAsync(connection, "Expired");
            // 上游错误正文可能包含敏感信息，只保存分类后的受控提示。
            var message = authExpired ? (connection.AutoRenew == true ? "认证失效，请查看连接的自动更新状态" : "认证失效，请更新平台凭证") :
                exception is OperationCanceledException ? "采集超时或服务停止，稍后重试" : "采集失败，请检查设备标识、参数或平台响应";
            var failures = Math.Min(device.FailureCount + 1, 10);
            var next = DateTime.UtcNow.AddSeconds(Math.Min(300, device.PollIntervalSeconds * Math.Pow(2, failures)));
            await db.Updateable<TclIotDevice>().SetColumns(x => new TclIotDevice
            { LastError = message, FailureCount = failures, NextPollAtUtc = next })
                .Where(x => x.Id == id && x.LeaseOwner == owner && x.Version == device.Version).ExecuteCommandAsync();
            if (cancellationToken.IsCancellationRequested) throw;
            throw new InvalidOperationException(message);
        }
        finally
        {
            await db.Updateable<TclIotDevice>().SetColumns(x => new TclIotDevice { LeaseOwner = null, LeaseUntilUtc = null })
                .Where(x => x.Id == id && x.LeaseOwner == owner).ExecuteCommandAsync();
        }
    }

    private static void ValidateIdentity(JsonElement data, string key, string expected)
    {
        if (!data.TryGetProperty(key, out var value) || value.GetString() != expected)
            throw new InvalidOperationException("平台返回的设备身份与配置不一致");
    }

    private async Task StoreAsync(ISqlSugarClient db, TclIotDevice device, TclIotConnection connection,
        string owner, Dictionary<string, object?> decoded, string raw, List<string> issues, CancellationToken cancellationToken)
    {
        await using var catalogLock = await EdgeModelFieldCatalogGuard.EnterAsync(db);
        await EdgeRealtimeFieldLatestStore.WriteGate.WaitAsync(cancellationToken);
        try
        {
            var fetched = DateTime.UtcNow;
            var local = DateTime.Now;
            var next = fetched.AddSeconds(device.PollIntervalSeconds);
            var transaction = await db.Ado.UseTranAsync(async () =>
            {
                // 与策略保存统一按配置锁、连接、设备的顺序访问。
                if (router != null) await EdgeSourceRouter.EnterConfigurationAsync(db);
                // 同时锁住连接和设备版本；保存配置与旧请求提交无法交错。
                var connectionLocked = await db.Updateable<TclIotConnection>().SetColumns(x => x.AuthStatus == "Valid")
                    .Where(x => x.Id == connection.Id && x.Version == connection.Version && x.Enabled).ExecuteCommandAsync();
                var updated = await db.Updateable<TclIotDevice>().SetColumns(x => new TclIotDevice
                { LastSuccessAtUtc = fetched, FailureCount = 0, LastError = null, NextPollAtUtc = next })
                    .Where(x => x.Id == device.Id && x.Version == device.Version && x.LeaseOwner == owner && x.LeaseUntilUtc > fetched).ExecuteCommandAsync();
                if (connectionLocked != 1 || updated != 1) throw new InvalidOperationException("配置或采集租约已变化");
                var recent = await db.Queryable<TclIotRecentSnapshot>().Where(x => x.DeviceId == device.Id)
                    .OrderBy(x => x.FetchedAtUtc)
                    .Select(x => new TclIotRecentSnapshot { Id = x.Id, DeviceId = x.DeviceId, Slot = x.Slot }).ToListAsync();
                var row = recent.Count >= 5 ? recent[0] : new TclIotRecentSnapshot { DeviceId = device.Id, Slot = Enumerable.Range(0, 5).Except(recent.Select(x => x.Slot)).First() };
                row.FetchedAtUtc = fetched; row.PayloadJson = raw; row.IssuesJson = System.Text.Json.JsonSerializer.Serialize(issues);
                if (row.Id == 0) await db.Insertable(row).ExecuteCommandAsync(); else await db.Updateable(row).ExecuteCommandAsync();
                var existing = router != null ? null : await db.Queryable<EdgeRealtimeDeviceSnapshotEntity>()
                    .FirstAsync(x => x.TenantMark == device.TenantMark && x.DeviceCode == device.DeviceMark);
                var snapshot = new EdgeRealtimeDeviceSnapshotEntity
                {
                    Id = existing?.Id ?? 0, TenantMark = device.TenantMark, DeviceCode = device.DeviceMark, ModelMark = device.ModelMark,
                    SourceKind = "TclIot", DataTime = local, ReceiveTime = local, CreateTime = existing?.CreateTime ?? local, UpdateTime = local,
                    // 上游 ts 为查询时刻，messageId 可为空，不伪装为生产事件时间或编号。
                    DataListJson = JsonConvert.SerializeObject(new[] { new EdgeRealtimeDataItemDto { Data = decoded } })
                };
                if (router != null)
                {
                    var decision = await router.ApplyAsync(db, snapshot, decoded, EdgeSourceRouter.Iot,
                        device.PollIntervalSeconds, cancellationToken);
                    if (!decision.Applied) return;
                }
                else
                {
                    await EdgeRealtimeFieldLatestStore.ApplyAsync(db, snapshot, existing);
                    if (snapshot.Id == 0) await db.Insertable(snapshot).ExecuteCommandAsync(); else await db.Updateable(snapshot).ExecuteCommandAsync();
                }
                var paths = (await db.Queryable<EdgeDashboardModelFieldCatalogEntity>()
                    .Where(x => x.ModelMark == device.ModelMark).Select(x => x.SourcePath).ToListAsync())
                    .ToHashSet(StringComparer.Ordinal);
                var parameterDefinitions = Parameters(device).ToDictionary(x => x.ParamMark, StringComparer.Ordinal);
                foreach (var pair in decoded)
                {
                    var path = "/data/" + pair.Key.Replace("~", "~0").Replace("/", "~1");
                    if (paths.Contains(path)) continue; // 保留人工移除状态和已有展示规则。
                    var field = new EdgeDashboardModelFieldCatalogEntity
                    {
                        ModelMark = device.ModelMark, SourcePath = path, FieldName = parameterDefinitions[pair.Key].DisplayName,
                        ValueType = parameterDefinitions[pair.Key].ValueType,
                        LastValueJson = JsonConvert.SerializeObject(pair.Value), SampleTenantMark = device.TenantMark, SampleDeviceMark = device.DeviceMark,
                        FirstSeenTime = local, LastSeenTime = local, CreateTime = local, UpdateTime = local
                    };
                    await db.Insertable(field).ExecuteCommandAsync();
                }
            });
            if (!transaction.IsSuccess) throw transaction.ErrorException ?? new InvalidOperationException("采集结果保存失败");
        }
        finally { EdgeRealtimeFieldLatestStore.WriteGate.Release(); }
    }
}
