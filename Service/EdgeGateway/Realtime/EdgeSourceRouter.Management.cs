using Model.EdgeGateway;
using SqlSugar;

namespace Service;

public sealed partial class EdgeSourceRouter
{
    private sealed class Reference
    {
        public string TenantMark { get; set; } = "";
        public string DeviceMark { get; set; } = "";
        public string LineCode { get; set; } = "";
        public string Label { get; set; } = "";
        public string? Path { get; set; }
        public string? ModelMark { get; set; }
    }

    private static Task<List<Reference>> References(ISqlSugarClient db) => db.Ado.SqlQueryAsync<Reference>("""
        SELECT b.TenantMark,b.DeviceMark,b.LineCode,'Robot / '+b.RobotCode Label,f.SourcePath Path,NULL ModelMark
        FROM EdgeDashboardRobotBinding b LEFT JOIN EdgeDashboardRobotFieldBinding f ON f.RobotBindingId=b.Id AND f.IsDelete=0 AND f.Enabled=1 WHERE b.IsDelete=0
        UNION ALL SELECT b.TenantMark,b.DeviceMark,b.LineCode,'Robot / '+b.RobotCode,r.SourcePath,NULL
        FROM EdgeDashboardRobotBinding b JOIN EdgeDashboardRobotStateRule r ON r.RobotBindingId=b.Id AND r.IsDelete=0 AND r.Enabled=1 WHERE b.IsDelete=0
        UNION ALL SELECT b.TenantMark,b.SourceDeviceMark,b.LineCode,'Device / '+b.DeviceCode,f.SourcePath,NULL
        FROM EdgeDashboardDeviceBinding b LEFT JOIN EdgeDashboardDeviceFieldBinding f ON f.DeviceBindingId=b.Id AND f.IsDelete=0 AND f.Enabled=1 WHERE b.IsDelete=0
        UNION ALL SELECT TenantMark,SourceDeviceMark,LineCode,'Device / '+DeviceCode,StatusSourcePath,NULL FROM EdgeDashboardDeviceBinding WHERE IsDelete=0
        UNION ALL SELECT TenantMark,DeviceMark,LineCode,'Output / '+FieldName,SourcePath,NULL FROM EdgeDashboardLineOutputBinding WHERE IsDelete=0
        UNION ALL SELECT b.TenantMark,b.DeviceMark,b.LineCode,'Card / '+b.CardName,f.SourcePath,b.ModelMark
        FROM EdgeDashboardDeviceCard b LEFT JOIN EdgeDashboardDeviceCardField f ON f.CardId=b.Id AND f.IsDelete=0 AND f.Enabled=1 WHERE b.IsDelete=0
        UNION ALL SELECT TenantMark,DeviceMark,LineCode,'Card / '+CardName,StatusSourcePath,ModelMark FROM EdgeDashboardDeviceCard WHERE IsDelete=0
        """);

    private static List<string> Issues(IEnumerable<Reference> refs, string? model, TclIotDevice? device)
    {
        if (device == null) return ["未匹配 IoT 设备"];
        var issues = new List<string>();
        if (!device.Enabled) issues.Add("IoT 设备未启用");
        if (!device.LastSuccessAtUtc.HasValue) issues.Add("尚无成功采集记录");
        if (!string.IsNullOrEmpty(model) && !Same(model, device.ModelMark) ||
            refs.Any(r => !string.IsNullOrEmpty(r.ModelMark) && !Same(r.ModelMark, device.ModelMark))) issues.Add("模型不一致");
        var paths = TclIotService.Parameters(device).Where(x => x.Enabled && !x.Missing)
            .Select(x => "/data/" + x.ParamMark.Replace("~", "~0").Replace("/", "~1")).ToHashSet(StringComparer.Ordinal);
        foreach (var path in refs.Select(x => x.Path).Where(x => !string.IsNullOrEmpty(x)).Distinct())
        {
            if (path is "/tenantMark" or "/deviceMark" or "/modelMark") continue;
            if (!paths.Any(p => p == path || path!.StartsWith(p + "/", StringComparison.Ordinal))) issues.Add("缺少字段 " + path);
        }
        return issues;
    }

    public async Task<object> OverviewAsync()
    {
        using var db = scope.GetConnection("calmadmin").CopyNew();
        var policies = await db.Queryable<EdgeSourcePolicy>().ToListAsync();
        var snapshots = await db.Queryable<EdgeRealtimeDeviceSnapshotEntity>()
            .Select(x => new EdgeRealtimeDeviceSnapshotEntity
            {
                TenantMark = x.TenantMark,
                DeviceCode = x.DeviceCode,
                ModelMark = x.ModelMark,
                SourceKind = x.SourceKind,
                ReceiveTime = x.ReceiveTime
            }).ToListAsync();
        var devices = await db.Queryable<TclIotDevice>().ToListAsync();
        var enabled = (await db.Queryable<TclIotConnection>().Where(x => x.Enabled).Select(x => x.Id).ToListAsync()).ToHashSet();
        var observations = (await db.Queryable<EdgeSourceCheckpoint>().IgnoreColumns(x => x.LatestJson).ToListAsync()).ToLookup(x => x.PolicyId);
        var refs = await References(db);
        var keys = refs.Select(x => Key(x.TenantMark, x.DeviceMark)).Concat(policies.Select(x => Key(x.TenantMark, x.DeviceMark)))
            .Concat(devices.Select(x => Key(x.TenantMark, x.DeviceMark))).Concat(snapshots.Select(x => Key(x.TenantMark ?? "", x.DeviceCode)))
            .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x);
        var bindings = refs.ToLookup(x => Key(x.TenantMark, x.DeviceMark), StringComparer.OrdinalIgnoreCase);
        var policyMap = policies.ToLookup(x => Key(x.TenantMark, x.DeviceMark), StringComparer.OrdinalIgnoreCase);
        var deviceMap = devices.ToLookup(x => Key(x.TenantMark, x.DeviceMark), StringComparer.OrdinalIgnoreCase);
        var snapMap = snapshots.ToLookup(x => Key(x.TenantMark ?? "", x.DeviceCode), StringComparer.OrdinalIgnoreCase);
        var redirected = policies.Where(x => x.IotAlias.Length > 0)
            .ToLookup(x => Key(x.TenantMark, x.IotAlias), StringComparer.OrdinalIgnoreCase);
        var pending = await db.Queryable<EdgePendingSample>().CountAsync();
        var failed = await db.Queryable<EdgePendingSample>().Where(x => x.Failures > 0).CountAsync();
        var rows = keys.Select(key =>
        {
            var p = policyMap[key].FirstOrDefault();
            var s = snapMap[key].FirstOrDefault();
            var parts = key.Split('\u001f', 2);
            var alias = p?.IotAlias ?? "";
            var d = deviceMap[alias == "" ? key : Key(parts[0], alias)].FirstOrDefault();
            var issues = Issues(bindings[key], s?.ModelMark, d);
            if (d != null && !enabled.Contains(d.ConnectionId)) issues.Add("IoT 连接未启用");
            var owner = redirected[key].FirstOrDefault();
            if (owner != null) issues.Add("IoT 已关联至旧设备 " + owner.DeviceMark);
            return new
            {
                TenantMark = parts[0],
                DeviceMark = parts[1],
                ModelMark = s?.ModelMark ?? d?.ModelMark ?? "",
                IotAlias = alias,
                IotDevice = d?.DeviceMark,
                Mode = p?.Mode ?? "Keep",
                Active = p?.Active ?? Original(s),
                Original = p?.Original ?? Original(s),
                Revision = p?.Revision ?? 0,
                LastReceived = s?.ReceiveTime,
                Lines = bindings[key].Select(x => x.LineCode).Distinct(),
                Bindings = bindings[key].Select(x => x.LineCode + " · " + x.Label).Distinct(),
                Issues = issues,
                PollIntervalSeconds = d?.PollIntervalSeconds,
                LastSuccessAtUtc = d?.LastSuccessAtUtc,
                Sources = observations[p?.Id ?? 0].Select(x => new { x.Kind, x.SeenAtUtc, x.PhysicalDevice, x.Decision })
            };
        }).ToArray();
        return new { rows, pending, failed, options = devices.Select(x => new { x.TenantMark, x.ModelMark, x.DeviceMark, x.Enabled }) };
    }

    public async Task<object> AuditAsync(string tenant, string device)
    {
        using var db = scope.GetConnection("calmadmin").CopyNew();
        var policy = await db.Queryable<EdgeSourcePolicy>().FirstAsync(x => x.TenantMark == tenant && x.DeviceMark == device);
        if (policy == null) return Array.Empty<EdgeSourceChange>();
        return await db.Queryable<EdgeSourceChange>().Where(x => x.PolicyId == policy.Id).OrderByDescending(x => x.Id).Take(100).ToListAsync();
    }

    public async Task SaveAsync(SourceChoice[] choices, string actor)
    {
        if (string.IsNullOrWhiteSpace(actor) || choices.Length is < 1 or > 500) throw new ArgumentException("一次请选择 1 至 500 台设备");
        using var db = scope.GetConnection("calmadmin").CopyNew();
        var tx = await db.Ado.UseTranAsync(async () =>
        {
            await LockAsync(db, "EdgeSources:configuration", true);
            var refs = await References(db);
            var devices = await db.Queryable<TclIotDevice>().ToListAsync();
            var policies = await db.Queryable<EdgeSourcePolicy>().ToListAsync();
            var enabled = (await db.Queryable<TclIotConnection>().Where(x => x.Enabled).Select(x => x.Id).ToListAsync()).ToHashSet();
            var snapshots = await db.Queryable<EdgeRealtimeDeviceSnapshotEntity>().IgnoreColumns(x => x.DataListJson).ToListAsync();
            foreach (var choice in choices)
            {
                var tenant = choice.TenantMark;
                var device = choice.DeviceMark;
                var alias = choice.IotAlias?.Trim() ?? "";
                if (string.IsNullOrWhiteSpace(tenant) || string.IsNullOrWhiteSpace(device) || choice.Mode is not
                    ("Keep" or "Http" or "Mqtt" or "TclIot" or "PreferIot" or "PreferLegacy"))
                    throw new ArgumentException("设备或来源策略不正确");
                var p = policies.FirstOrDefault(x => Same(x.TenantMark, tenant) && Same(x.DeviceMark, device));
                if ((p?.Revision ?? 0) != choice.Revision) throw new ArgumentException($"{device} 策略已更新，请刷新");
                var snapshot = snapshots.FirstOrDefault(x => Same(x.TenantMark, tenant) && Same(x.DeviceCode, device));
                var links = refs.Where(x => Same(x.TenantMark, tenant) && Same(x.DeviceMark, device)).ToArray();
                var direct = devices.FirstOrDefault(x => Same(x.TenantMark, tenant) && Same(x.DeviceMark, device));
                if (p == null && snapshot == null && links.Length == 0 && direct == null) throw new ArgumentException("找不到业务设备");
                if (alias != "" && (direct != null || Same(alias, device) ||
                    policies.Any(x => Same(x.TenantMark, tenant) && Same(x.IotAlias, alias) && !Same(x.DeviceMark, device)) ||
                    refs.Any(x => Same(x.TenantMark, tenant) && Same(x.DeviceMark, alias))))
                    throw new ArgumentException($"{device} 别名冲突或来源设备已有直接绑定，不能重定向");
                if (alias != "" || choice.Mode is "TclIot" or "PreferIot" || choice.Mode == "PreferLegacy" && direct != null)
                {
                    if (policies.Any(x => Same(x.TenantMark, tenant) && Same(x.IotAlias, device)))
                        throw new ArgumentException($"{device} 的 IoT 来源已关联至其他业务设备，请先解除原别名");
                    var d = alias == "" ? direct : devices.FirstOrDefault(x => Same(x.TenantMark, tenant) && Same(x.DeviceMark, alias));
                    var issues = Issues(links, snapshot?.ModelMark, d);
                    if (d != null && !enabled.Contains(d.ConnectionId)) issues.Add("IoT 连接未启用");
                    if (issues.Count > 0) throw new ArgumentException($"{device} 无法切换：{string.Join("，", issues.Take(4))}");
                }
                if (p == null)
                {
                    p = new EdgeSourcePolicy { TenantMark = tenant, DeviceMark = device, Original = Original(snapshot), Active = Original(snapshot) };
                    p.Id = await db.Insertable(p).ExecuteReturnBigIdentityAsync();
                    policies.Add(p);
                }
                var before = Describe(p);
                p.Mode = choice.Mode;
                p.IotAlias = alias;
                p.Revision++;
                await db.Updateable(p).ExecuteCommandAsync();
                await Audit(db, p, actor, before);
            }
        });
        if (!tx.IsSuccess) throw tx.ErrorException ?? new InvalidOperationException("策略保存失败");
    }
}
