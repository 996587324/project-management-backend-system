using SqlSugar;

namespace Model.EdgeGateway;

[SugarTable("EdgeDeviceSourcePolicy")]
[SugarIndex("UX_EdgePolicy_Key", nameof(TenantMark), OrderByType.Asc, nameof(DeviceMark), OrderByType.Asc, true)]
public sealed class EdgeSourcePolicy
{
    [SugarColumn(IsPrimaryKey = true, IsIdentity = true)] public long Id { get; set; }
    [SugarColumn(Length = 64)] public string TenantMark { get; set; } = "";
    [SugarColumn(Length = 128)] public string DeviceMark { get; set; } = "";
    [SugarColumn(Length = 128)] public string IotAlias { get; set; } = "";
    [SugarColumn(Length = 20)] public string Mode { get; set; } = "Keep";
    [SugarColumn(Length = 16)] public string Original { get; set; } = "";
    [SugarColumn(Length = 16)] public string Active { get; set; } = "";
    public int Revision { get; set; }
    public int TimeoutSeconds { get; set; }
    public int Generation { get; set; }
    [SugarColumn(IsNullable = true)] public DateTime? SwitchedAtUtc { get; set; }
}

[SugarTable("EdgeDeviceSourceCheckpoint")]
[SugarIndex("UX_EdgeSource_Seen", nameof(PolicyId), OrderByType.Asc, nameof(Kind), OrderByType.Asc, true)]
public sealed class EdgeSourceCheckpoint
{
    [SugarColumn(IsPrimaryKey = true, IsIdentity = true)] public long Id { get; set; }
    public long PolicyId { get; set; }
    [SugarColumn(Length = 16)] public string Kind { get; set; } = "";
    [SugarColumn(Length = 128)] public string PhysicalDevice { get; set; } = "";
    [SugarColumn(Length = 64)] public string ModelMark { get; set; } = "";
    [SugarColumn(Length = 128)] public string LastMessageId { get; set; } = "";
    [SugarColumn(ColumnDataType = "nvarchar(max)")] public string LatestJson { get; set; } = "[]";
    public DateTime SeenAtUtc { get; set; }
    [SugarColumn(ColumnDataType = "datetime2")] public DateTime DataTime { get; set; }
    [SugarColumn(Length = 32)] public string Decision { get; set; } = "";
}

[SugarTable("EdgeDeviceSourceSwitchLog")]
public sealed class EdgeSourceChange
{
    [SugarColumn(IsPrimaryKey = true, IsIdentity = true)] public long Id { get; set; }
    public long PolicyId { get; set; }
    [SugarColumn(Length = 128)] public string Actor { get; set; } = "";
    [SugarColumn(Length = 256)] public string Before { get; set; } = "";
    [SugarColumn(Length = 256)] public string After { get; set; } = "";
    public DateTime AtUtc { get; set; } = DateTime.UtcNow;
}

// 仅保存未处理的看板样本，统计与删除在同一事务完成。
[SugarTable("EdgeDashboardPendingSample")]
[SugarIndex("IX_EdgePending_Device", nameof(PolicyId), OrderByType.Asc, nameof(Id), OrderByType.Asc)]
public sealed class EdgePendingSample
{
    [SugarColumn(IsPrimaryKey = true, IsIdentity = true)] public long Id { get; set; }
    public long PolicyId { get; set; }
    [SugarColumn(ColumnDataType = "nvarchar(max)")] public string Payload { get; set; } = "";
    public DateTime DueUtc { get; set; }
    public int Failures { get; set; }
}

[SugarTable("EdgeOutputSourceCheckpoint")]
public sealed class EdgeOutputSourceCheckpoint
{
    [SugarColumn(IsPrimaryKey = true)] public long BindingId { get; set; }
    public long PolicyId { get; set; }
    public int Generation { get; set; }
}

public sealed record SourceChoice(string TenantMark, string DeviceMark, int Revision, string Mode, string? IotAlias);