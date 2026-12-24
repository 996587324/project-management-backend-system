using Model.EdgeGateway;
using Newtonsoft.Json;
using SqlSugar;

namespace Service;

public sealed partial class EdgeSourceRouter(SqlSugarScope scope)
{
    public const string Iot = "TclIot";
    private static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    private static string Original(EdgeRealtimeDeviceSnapshotEntity? x) =>
        x == null ? "" : string.IsNullOrWhiteSpace(x.SourceKind) ? "Http" : x.SourceKind;
    private static string Describe(EdgeSourcePolicy p) => $"{p.Mode} / {p.Active} / {p.IotAlias}";
    private static Task Audit(ISqlSugarClient db, EdgeSourcePolicy p, string actor, string before) =>
        db.Insertable(new EdgeSourceChange { PolicyId = p.Id, Actor = actor, Before = before, After = Describe(p) }).ExecuteCommandAsync();

    // 共享配置锁允许多台设备并发。策略变更持排他锁，设备锁保护跨实例的首条写入。
    private static Task LockAsync(ISqlSugarClient db, string resource, bool exclusive) =>
        db.Ado.ExecuteCommandAsync("""
            DECLARE @rc int;
            EXEC @rc=sys.sp_getapplock @Resource=@resourceName,@LockMode=@mode,
                @LockOwner='Transaction',@LockTimeout=10000;
            IF @rc<0 THROW 51000,'source lock timeout',1;
            """, new { resourceName = resource, mode = exclusive ? "Exclusive" : "Shared" });

    internal static Task EnterConfigurationAsync(ISqlSugarClient db) =>
        LockAsync(db, "EdgeSources:configuration", false);

    private static bool Accept(EdgeSourcePolicy p, string kind, List<EdgeSourceCheckpoint> seen, DateTime now)
    {
        if (p.Mode == "Keep") return p.Original.Length == 0 || p.Original == kind;
        if (p.Mode is "Http" or "Mqtt" or Iot) return p.Mode == kind;
        var primary = p.Mode == "PreferIot" ? Iot : p.Original == "Mqtt" ? "Mqtt" : "Http";
        if (kind == primary) return true;
        bool Fresh(EdgeSourceCheckpoint x) => x.Decision is "SnapshotApplied" or "Standby" &&
            x.SeenAtUtc.AddSeconds(Math.Max(90, p.TimeoutSeconds)) > now;
        return !seen.Any(x => x.Kind == primary && Fresh(x)) &&
            (kind == p.Active || !seen.Any(x => x.Kind == p.Active && Fresh(x)));
    }

    internal sealed record Pending(EdgeDashboardTelemetrySampleDto Sample, Dictionary<string, object?> Reported);

    // 调用者已开启事务。候选来源仅更新自己的观察记录，不能修改业务快照或触发推送。
    internal async Task<(bool Applied, EdgeRealtimeDeviceSnapshotEntity? Previous, string Reason)> ApplyAsync(
        ISqlSugarClient db, EdgeRealtimeDeviceSnapshotEntity input, Dictionary<string, object?> reported,
        string kind, int pollSeconds, CancellationToken token)
    {
        var tenant = input.TenantMark!;
        var physical = input.DeviceCode;
        if (kind != Iot) await EnterConfigurationAsync(db);
        if (kind == Iot)
        {
            var alias = await db.Queryable<EdgeSourcePolicy>().FirstAsync(x => x.TenantMark == tenant && x.IotAlias == physical);
            if (alias != null) input.DeviceCode = alias.DeviceMark;
        }
        var device = input.DeviceCode;
        await LockAsync(db, $"EdgeSources:{tenant}:{device}".ToUpperInvariant(), true);
        var previous = await db.Queryable<EdgeRealtimeDeviceSnapshotEntity>()
            .FirstAsync(x => x.TenantMark == tenant && x.DeviceCode == device);
        var p = await db.Queryable<EdgeSourcePolicy>().FirstAsync(x => x.TenantMark == tenant && x.DeviceMark == device);
        if (p == null)
        {
            p = new EdgeSourcePolicy { TenantMark = tenant, DeviceMark = device, Original = Original(previous), Active = Original(previous) };
            p.Id = await db.Insertable(p).ExecuteReturnBigIdentityAsync();
        }
        if (kind == Iot && p.IotAlias.Length > 0 && !Same(p.IotAlias, physical)) return (false, previous, "OtherAlias");
        var seen = await db.Queryable<EdgeSourceCheckpoint>().Where(x => x.PolicyId == p.Id)
            .IgnoreColumns(x => x.LatestJson).ToListAsync();
        var current = seen.FirstOrDefault(x => x.Kind == kind);
        if (current != null && Same(current.PhysicalDevice, physical))
        {
            if (current.Decision != "ModelConflict" && input.DataTime < current.DataTime) return (false, previous, "OlderIgnored");
            if (current.Decision != "ModelConflict" && !string.IsNullOrEmpty(input.MessageId) && input.MessageId == current.LastMessageId)
                return (false, previous, "Duplicate");
        }
        var now = DateTime.UtcNow;
        input.ModelMark ??= previous?.ModelMark;
        input.DataType ??= previous?.DataType;
        var conflict = !string.IsNullOrEmpty(previous?.ModelMark) && !Same(previous.ModelMark, input.ModelMark);
        var reason = conflict ? "ModelConflict" :
            !Accept(p, kind, seen, now) ? "Standby" :
            previous != null && input.DataTime < previous.DataTime ? "OlderIgnored" : "SnapshotApplied";
        var check = new EdgeSourceCheckpoint
        {
            Id = current?.Id ?? 0,
            PolicyId = p.Id,
            Kind = kind,
            PhysicalDevice = physical,
            ModelMark = input.ModelMark ?? "",
            LastMessageId = input.MessageId ?? "",
            DataTime = input.DataTime,
            LatestJson = input.DataListJson,
            SeenAtUtc = now,
            Decision = reason
        };
        if (check.Id == 0) await db.Insertable(check).ExecuteCommandAsync();
        else await db.Updateable(check).ExecuteCommandAsync();
        if (reason != "SnapshotApplied") return (false, previous, reason);

        var before = Describe(p);
        var switched = p.Active != kind || current != null && !Same(current.PhysicalDevice, physical);
        if (p.Original.Length == 0) p.Original = kind;
        if (switched)
        {
            if (p.Active.Length > 0) p.Generation++;
            p.Active = kind;
            p.SwitchedAtUtc = now;
            await Audit(db, p, "system", before);
        }
        var timeout = kind == Iot ? pollSeconds * 3 : 0;
        if (switched || p.TimeoutSeconds != timeout)
        {
            p.TimeoutSeconds = timeout;
            await db.Updateable(p).ExecuteCommandAsync();
        }

        input.SourceKind = kind;
        input.Id = previous?.Id ?? 0;
        input.CreateTime = previous?.CreateTime ?? input.ReceiveTime;
        var merged = await EdgeRealtimeFieldLatestStore.ApplyAsync(db, input, previous);
        if (input.Id == 0) input.Id = await db.Insertable(input).ExecuteReturnBigIdentityAsync();
        else await db.Updateable(input).ExecuteCommandAsync();

        // IoT 已经维护了字段目录，无看板绑定时不排队，避免高频无效统计。
        if (kind == Iot && await db.Ado.GetIntAsync("""
            SELECT CASE WHEN EXISTS(SELECT 1 FROM EdgeDashboardRobotBinding WHERE TenantMark=@tenant AND DeviceMark=@device AND Enabled=1 AND IsDelete=0)
              OR EXISTS(SELECT 1 FROM EdgeDashboardDeviceBinding WHERE TenantMark=@tenant AND SourceDeviceMark=@device AND Enabled=1 AND IsDelete=0)
              OR EXISTS(SELECT 1 FROM EdgeDashboardLineOutputBinding WHERE TenantMark=@tenant AND DeviceMark=@device AND Enabled=1 AND IsDelete=0)
              OR EXISTS(SELECT 1 FROM EdgeDashboardDeviceCard WHERE TenantMark=@tenant AND DeviceMark=@device AND Enabled=1 AND IsDelete=0)
              THEN 1 ELSE 0 END
            """, new { tenant, device }) == 0) return (true, previous, reason);
        var sample = new EdgeDashboardTelemetrySampleDto
        {
            TenantMark = tenant,
            DeviceMark = device,
            ModelMark = input.ModelMark,
            DataType = input.DataType,
            DataTime = input.DataTime,
            ReceiveTime = input.ReceiveTime,
            MessageId = input.MessageId,
            SourceTimestamp = input.SourceTimestamp,
            Data = merged,
            ReportedData = reported,
            SourcePolicyId = p.Id,
            SourceGeneration = p.Generation,
            SourceTimeoutSeconds = timeout,
            IsIotPoll = kind == Iot
        };
        await EdgeDeviceCardPushService.CaptureAsync(db, sample, token);
        await db.Insertable(new EdgePendingSample
        {
            PolicyId = p.Id,
            DueUtc = now,
            Payload = JsonConvert.SerializeObject(new Pending(sample, reported))
        }).ExecuteCommandAsync();
        return (true, previous, reason);
    }
}
