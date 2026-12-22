using SqlSugar;
namespace Model.Maintenance;

[SugarTable("MaintenanceDeploymentPolicy")]
public sealed class MaintenanceDeploymentPolicy
{
 [SugarColumn(IsPrimaryKey=true)] public long TaskId { get; set; }
 public DateTime WindowStartUtc { get; set; }
 public DateTime WindowEndUtc { get; set; }
 public int BatchSize { get; set; }
 public int ReleasedCount { get; set; }
 public int MaxParallel { get; set; }
 public int PerLineParallel { get; set; }
 public int Revision { get; set; } = 1;
}
[SugarTable("MaintenanceInstallPermit")]
[SugarIndex("UX_MaintenancePermitRequest", nameof(TargetId),OrderByType.Asc,nameof(RequestId),OrderByType.Asc,true)]
public sealed class MaintenanceInstallPermit
{
 [SugarColumn(IsPrimaryKey=true,IsIdentity=true)] public long Id {get;set;}
 public long TargetId {get;set;}
 public long TerminalId {get;set;}
 public long TaskId {get;set;}
 [SugarColumn(Length=64)] public string RequestId {get;set;} = "";
 [SugarColumn(Length=64)] public string LineCode {get;set;} = "";
 public DateTime ExpiresUtc {get;set;}
 public DateTime IssuedUtc {get;set;}
 public bool Occupied {get;set;} = true;
 [SugarColumn(IsNullable=true)] public DateTime? ClosedUtc {get;set;}
}
public sealed record DeploymentInput(DateTimeOffset WindowStart,DateTimeOffset WindowEnd,int BatchSize,int MaxParallel,int PerLineParallel);
public sealed record PermitInput(long AttemptId,string RequestId,long ReleaseId,string Sha256,string CurrentVersion,bool LocalReady,DateTimeOffset ObservedAt);
