using SqlSugar;
namespace Model.Maintenance;
[SugarTable("MaintenanceApproval")]
public sealed class MaintenanceApproval
{
 [SugarColumn(IsPrimaryKey=true)] public long TaskId {get;set;}
 [SugarColumn(Length=64)] public string Digest {get;set;} = "";
 [SugarColumn(Length=128)] public string SubmittedBy {get;set;} = "";
 public DateTime SubmittedUtc {get;set;}
 [SugarColumn(Length=128)] public string ApprovedBy {get;set;} = "";
 [SugarColumn(IsNullable=true)] public DateTime? ApprovedUtc {get;set;}
}
[SugarTable("MaintenanceAudit")]
public sealed class MaintenanceAudit
{
 [SugarColumn(IsPrimaryKey=true,IsIdentity=true)] public long Id {get;set;}
 public long TaskId {get;set;}
 [SugarColumn(Length=128)] public string ActorId {get;set;} = "";
 [SugarColumn(Length=64)] public string Action {get;set;} = "";
 [SugarColumn(Length=2000)] public string Detail {get;set;} = "";
 public DateTime CreatedUtc {get;set;} = DateTime.UtcNow;
}
public sealed record ReviewInput(string Note);
public sealed record ReconcileInput(long PermitId,string ActualVersion,string Note,bool Confirmed);
