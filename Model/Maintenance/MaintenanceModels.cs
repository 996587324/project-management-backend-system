using SqlSugar;
namespace Model.Maintenance;
[SugarTable("MaintenanceTerminal")]
public sealed class MaintenanceTerminal
{
 [SugarColumn(IsPrimaryKey=true,IsIdentity=true)] public long Id {get;set;}
 [SugarColumn(Length=64)] public string DeviceId {get;set;} = Guid.NewGuid().ToString("N");
 [SugarColumn(Length=128)] public string Name {get;set;} = "";
 [SugarColumn(Length=64)] public string LineCode {get;set;} = "";
 [SugarColumn(Length=64)] public string ProcessCode {get;set;} = "";
 [SugarColumn(Length=64)] public string StationCode {get;set;} = "";
 [SugarColumn(Length=64)] public string CredentialDigest {get;set;} = "";
 [SugarColumn(Length=64)] public string CurrentVersion {get;set;} = "";
 public bool Locked {get;set;}
 public bool Enabled {get;set;} = true;
 [SugarColumn(IsNullable=true)] public DateTime? LastHeartbeatUtc {get;set;}
 [SugarColumn(Length=32)] public string ProductionStatus {get;set;} = "unknown";
 public long LastSeq {get;set;} = -1;
 [SugarColumn(Length=64)] public string BootId {get;set;} = "";
 [SugarColumn(Length=64)] public string RegistrationDigest {get;set;} = "";
 public DateTime RegistrationExpiresUtc {get;set;}
}
[SugarTable("MaintenanceRelease")]
public sealed class MaintenanceRelease
{
 [SugarColumn(IsPrimaryKey=true,IsIdentity=true)] public long Id {get;set;}
 [SugarColumn(Length=64)] public string Version {get;set;} = "";
 [SugarColumn(Length=64)] public string Sha256 {get;set;} = "";
 public long SizeBytes {get;set;}
 [SugarColumn(Length=64)] public string StorageKey {get;set;} = "";
 [SugarColumn(ColumnDataType="nvarchar(2000)")] public string Notes {get;set;} = "";
 public DateTime CreatedUtc {get;set;} = DateTime.UtcNow;
}
[SugarTable("MaintenanceTask")]
public sealed class MaintenanceTask
{
 [SugarColumn(IsPrimaryKey=true,IsIdentity=true)] public long Id {get;set;}
 public long ReleaseId {get;set;}
 [SugarColumn(Length=128)] public string Name {get;set;} = "";
 [SugarColumn(Length=32)] public string State {get;set;} = "draft";
 public DateTime CreatedUtc {get;set;} = DateTime.UtcNow;
}
[SugarTable("MaintenanceTarget")]
public sealed class MaintenanceTarget
{
 [SugarColumn(IsPrimaryKey=true,IsIdentity=true)] public long Id {get;set;}
 public long TaskId {get;set;}
 public long TerminalId {get;set;}
 [SugarColumn(Length=32)] public string State {get;set;} = "pending";
 [SugarColumn(Length=64)] public string ActualVersion {get;set;} = "";
 public long Seq {get;set;} = -1;
 [SugarColumn(IsNullable=true)] public DateTime? UpdatedUtc {get;set;}
}
public sealed record TerminalInput(string Name,string LineCode,string ProcessCode,string StationCode);
public sealed record HeartbeatInput(string BootId,long Seq,string CurrentVersion,string ProductionStatus);
public sealed record RegisterInput(string RegistrationCode,string AppId);
public sealed record TaskInput(string Name,long ReleaseId,long[] TerminalIds);
public sealed record ResultInput(long TaskId,long AttemptId,long Seq,string Status,string ActualVersion);
