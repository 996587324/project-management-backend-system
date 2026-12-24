using SqlSugar;

namespace Model.EdgeGateway;

[SugarTable("EdgeTclIotConnection")]
public sealed class TclIotConnection
{
    [SugarColumn(IsPrimaryKey = true, IsIdentity = true)] public int Id { get; set; }
    [SugarColumn(ColumnDataType = "nvarchar(128)")] public string Name { get; set; } = "";
    [SugarColumn(ColumnDataType = "nvarchar(max)")] public string ProtectedToken { get; set; } = "";
    public bool Enabled { get; set; }
    public int Version { get; set; } = 1;
    [SugarColumn(Length = 32)] public string AuthStatus { get; set; } = "NotTested";
    [SugarColumn(IsNullable = true)] public bool? AutoRenew { get; set; }
    [SugarColumn(IsNullable = true, ColumnDataType = "nvarchar(128)")] public string? LoginUser { get; set; }
    [SugarColumn(IsNullable = true, ColumnDataType = "nvarchar(max)")] public string? ProtectedPassword { get; set; }
    [SugarColumn(IsNullable = true)] public int? RefreshIntervalMinutes { get; set; }
    [SugarColumn(IsNullable = true)] public DateTime? NextRefreshAtUtc { get; set; }
    [SugarColumn(IsNullable = true)] public DateTime? LastRefreshAtUtc { get; set; }
    [SugarColumn(IsNullable = true, Length = 32)] public string? RefreshStatus { get; set; }
    [SugarColumn(IsNullable = true, ColumnDataType = "nvarchar(256)")] public string? RefreshError { get; set; }
    [SugarColumn(IsNullable = true, Length = 64)] public string? RefreshLeaseOwner { get; set; }
    [SugarColumn(IsNullable = true)] public DateTime? RefreshLeaseUntilUtc { get; set; }
}

[SugarTable("EdgeTclIotDevice")]
[SugarIndex("UX_TclIotDevice_Identity", nameof(TenantMark), OrderByType.Asc, nameof(DeviceMark), OrderByType.Asc, true)]
public sealed class TclIotDevice
{
    [SugarColumn(IsPrimaryKey = true, IsIdentity = true)] public int Id { get; set; }
    public int ConnectionId { get; set; }
    [SugarColumn(ColumnDataType = "nvarchar(128)")] public string Name { get; set; } = "";
    [SugarColumn(Length = 64)] public string TenantMark { get; set; } = "";
    [SugarColumn(Length = 64)] public string ModelMark { get; set; } = "";
    [SugarColumn(Length = 128)] public string DeviceMark { get; set; } = "";
    [SugarColumn(Length = 64)] public string PlatformDeviceId { get; set; } = "";
    public int PollIntervalSeconds { get; set; } = 180;
    public bool Enabled { get; set; }
    public int Version { get; set; } = 1;
    [SugarColumn(ColumnDataType = "nvarchar(max)")] public string ParametersJson { get; set; } = "[]";
    public DateTime NextPollAtUtc { get; set; } = DateTime.UtcNow;
    [SugarColumn(IsNullable = true)] public DateTime? NextCatalogAtUtc { get; set; } = DateTime.UtcNow;
    [SugarColumn(IsNullable = true)] public DateTime? LastCatalogAtUtc { get; set; }
    [SugarColumn(IsNullable = true)] public DateTime? CatalogLeaseUntilUtc { get; set; }
    [SugarColumn(IsNullable = true, Length = 256)] public string? CatalogError { get; set; }
    [SugarColumn(IsNullable = true)] public DateTime? LastSuccessAtUtc { get; set; }
    [SugarColumn(IsNullable = true)] public DateTime? LastAttemptAtUtc { get; set; }
    [SugarColumn(IsNullable = true, Length = 64)] public string? LeaseOwner { get; set; }
    [SugarColumn(IsNullable = true)] public DateTime? LeaseUntilUtc { get; set; }
    [SugarColumn(IsNullable = true, ColumnDataType = "nvarchar(512)")] public string? LastError { get; set; }
    public int FailureCount { get; set; }
}

[SugarTable("EdgeTclIotRecentSnapshot")]
[SugarIndex("UX_TclIotRecent_Slot", nameof(DeviceId), OrderByType.Asc, nameof(Slot), OrderByType.Asc, true)]
public sealed class TclIotRecentSnapshot
{
    [SugarColumn(IsPrimaryKey = true, IsIdentity = true)] public long Id { get; set; }
    public int DeviceId { get; set; }
    public int Slot { get; set; }
    public DateTime FetchedAtUtc { get; set; }
    [SugarColumn(ColumnDataType = "nvarchar(max)")] public string PayloadJson { get; set; } = "{}";
    [SugarColumn(ColumnDataType = "nvarchar(max)")] public string IssuesJson { get; set; } = "[]";
}

public sealed class TclIotParameter
{
    public string ParamMark { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string ValueType { get; set; } = "String";
    public bool Enabled { get; set; } = true;
    public bool Missing { get; set; }
}

[SugarTable("EdgeTclIotCatalogChange")]
[SugarIndex("IX_TclIotCatalog_Device", nameof(DeviceId), OrderByType.Asc, nameof(Id), OrderByType.Desc)]
public sealed class TclIotCatalogChange
{
    [SugarColumn(IsPrimaryKey = true, IsIdentity = true)] public long Id { get; set; }
    public int DeviceId { get; set; }
    public DateTime AtUtc { get; set; } = DateTime.UtcNow;
    [SugarColumn(ColumnDataType = "nvarchar(max)")] public string Added { get; set; } = "[]";
    [SugarColumn(ColumnDataType = "nvarchar(max)")] public string Removed { get; set; } = "[]";
    [SugarColumn(ColumnDataType = "nvarchar(max)")] public string Restored { get; set; } = "[]";
}

public sealed class TclIotConnectionSave
{
    public int Id { get; set; }
    public int Version { get; set; }
    public string Name { get; set; } = "";
    public string? Token { get; set; }
    public bool Enabled { get; set; }
    public bool? AutoRenew { get; set; }
    public string? LoginUser { get; set; }
    public string? LoginPassword { get; set; }
    public int? RefreshIntervalMinutes { get; set; }
}

public sealed class TclIotLoginResult
{
    public string? Token { get; init; }
    public bool NeedsInteraction { get; init; }
    public string Message { get; init; } = "";
}

public sealed class TclIotDeviceSave
{
    public int Id { get; set; }
    public int Version { get; set; }
    public int ConnectionId { get; set; }
    public string Name { get; set; } = "";
    public string TenantMark { get; set; } = "";
    public string ModelMark { get; set; } = "";
    public string DeviceMark { get; set; } = "";
    public string PlatformDeviceId { get; set; } = "";
    public int PollIntervalSeconds { get; set; } = 180;
    public bool Enabled { get; set; }
}

public sealed class TclIotParameterSave
{
    public int Version { get; set; }
    public List<TclIotParameter> Parameters { get; set; } = [];
}
