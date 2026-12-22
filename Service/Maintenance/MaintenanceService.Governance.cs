using Model.Maintenance;
using SqlSugar;
using System.Text.Json;
namespace Service;
public sealed partial class MaintenanceService
{
 private static Task Audit(ISqlSugarClient db,long task,string actor,string action,string detail)=>
  db.Insertable(new MaintenanceAudit{TaskId=task,ActorId=Required(actor,128),Action=action,Detail=Required(detail,2000)}).ExecuteCommandAsync();
 private static async Task<string> ApprovalDigest(ISqlSugarClient db,long taskId)
 {
  var task=await db.Queryable<MaintenanceTask>().InSingleAsync(taskId)??throw new ArgumentException("任务不存在");
  var policy=await db.Queryable<MaintenanceDeploymentPolicy>().InSingleAsync(taskId)??throw new ArgumentException("请先配置维护窗口和批次");
  var release=await db.Queryable<MaintenanceRelease>().InSingleAsync(task.ReleaseId);
  var targets=await db.Queryable<MaintenanceTarget>().Where(t=>t.TaskId==taskId).OrderBy(t=>t.Id).Select(t=>new {t.Id,t.TerminalId}).ToListAsync();
  return Digest(JsonSerializer.Serialize(new{task.ReleaseId,release.Sha256,release.Version,policy.WindowStartUtc,policy.WindowEndUtc,policy.BatchSize,policy.MaxParallel,policy.PerLineParallel,targets}));
 }
 private static async Task RequireApproval(ISqlSugarClient db,long task)
 {
  var approval=await db.Queryable<MaintenanceApproval>().InSingleAsync(task);
  if(approval?.ApprovedUtc==null||approval.SubmittedBy==approval.ApprovedBy||approval.Digest!=await ApprovalDigest(db,task))
   throw new ArgumentException("任务未经有效复核，请提交审核后由其他管理员批准");
 }
 public async Task Submit(long id,string actor)
 {
  actor=Required(actor,128);
  using var db=Db;await Lock(db);
  try{
   var task=await db.Queryable<MaintenanceTask>().InSingleAsync(id);
   if(task?.State!="draft")throw new ArgumentException("仅草稿任务可以提交审核");
   var approval=new MaintenanceApproval{TaskId=id,Digest=await ApprovalDigest(db,id),SubmittedBy=actor,SubmittedUtc=DateTime.UtcNow};
   if(await db.Queryable<MaintenanceApproval>().AnyAsync(a=>a.TaskId==id))await db.Updateable(approval).ExecuteCommandAsync();else await db.Insertable(approval).ExecuteCommandAsync();
   await db.Updateable<MaintenanceTask>().SetColumns(t=>t.State=="pendingApproval").Where(t=>t.Id==id).ExecuteCommandAsync();
   await Audit(db,id,actor,"submit",approval.Digest);
   await db.Ado.CommitTranAsync();
  }catch{await db.Ado.RollbackTranAsync();throw;}
 }
 public async Task Review(long id,string actor,bool approve,string note)
 {
  actor=Required(actor,128);note=Required(note,1000);
  using var db=Db;await Lock(db);
  try{
   var task=await db.Queryable<MaintenanceTask>().InSingleAsync(id);
   var approval=await db.Queryable<MaintenanceApproval>().InSingleAsync(id);
   if(task?.State!="pendingApproval"||approval==null)throw new ArgumentException("任务不在待审核状态");
   if(actor==approval.SubmittedBy)throw new ArgumentException("提交人不能审核自己的任务");
   if(approve&&approval.Digest!=await ApprovalDigest(db,id))throw new ArgumentException("包、名单或策略已变化，请重新提交");
   if(approve){
    approval.ApprovedBy=actor;approval.ApprovedUtc=DateTime.UtcNow;
    await db.Updateable(approval).ExecuteCommandAsync();
   } else await db.Deleteable<MaintenanceApproval>().Where(a=>a.TaskId==id).ExecuteCommandAsync();
   var state=approve?"approved":"draft";
   await db.Updateable<MaintenanceTask>().SetColumns(t=>t.State==state).Where(t=>t.Id==id).ExecuteCommandAsync();
   await Audit(db,id,actor,approve?"approve":"reject",note);
   await db.Ado.CommitTranAsync();
  }catch{await db.Ado.RollbackTranAsync();throw;}
 }
 public async Task<object> Audits(long id)
 {
  using var db=Db;
  return await db.Queryable<MaintenanceAudit>().Where(a=>a.TaskId==id).OrderBy(a=>a.Id,OrderByType.Desc).Take(500).ToListAsync();
 }
 public async Task<object> Occupations(long task)
 {
  using var db=Db;
  return await db.Queryable<MaintenanceInstallPermit>().Where(p=>p.TaskId==task&&p.Occupied).Select(p=>new {p.Id,p.TargetId,p.TerminalId,p.LineCode,p.IssuedUtc,p.ExpiresUtc}).ToListAsync();
 }
 public async Task Reconcile(long id,ReconcileInput input,string actor)
 {
  var actual=Required(input.ActualVersion,64);var note=Required(input.Note,1000);actor=Required(actor,128);
  if(!input.Confirmed)throw new ArgumentException("请确认已现场核实进程停止或恢复运行，且不在安装中");
  using var db=Db;await Lock(db);
  try{
   var permit=await db.Queryable<MaintenanceInstallPermit>().InSingleAsync(input.PermitId);
   if(permit==null||permit.TaskId!=id)throw new ArgumentException("当前任务不存在该许可");
   if(!permit.Occupied)throw new ArgumentException("许可已解除，请刷新页面");
   var now=DateTime.UtcNow;
   if(permit.ExpiresUtc>now)throw new ArgumentException("许可仍有效，需等待过期后核实");
   var terminal=await db.Queryable<MaintenanceTerminal>().InSingleAsync(permit.TerminalId);
   if(terminal.LastHeartbeatUtc==null||terminal.LastHeartbeatUtc<now.AddSeconds(-90)||terminal.LastHeartbeatUtc<permit.IssuedUtc||
      terminal.ProductionStatus!="idle"||terminal.CurrentVersion!=actual)
     throw new ArgumentException("需要许可签发后的有效空闲心跳，且实际版本与核实版本一致");
   await db.Updateable<MaintenanceInstallPermit>().SetColumns(p=>new MaintenanceInstallPermit{Occupied=false,ClosedUtc=now}).Where(p=>p.Id==permit.Id&&p.Occupied).ExecuteCommandAsync();
   await db.Updateable<MaintenanceTarget>().SetColumns(t=>new MaintenanceTarget{State="reconciled",ActualVersion=actual,UpdatedUtc=now}).Where(t=>t.Id==permit.TargetId).ExecuteCommandAsync();
   await db.Updateable<MaintenanceTask>().SetColumns(t=>t.State=="paused").Where(t=>t.Id==id&&t.State!="withdrawn").ExecuteCommandAsync();
   await Audit(db,id,actor,"reconcile",$"permit={permit.Id}; version={actual}; {note}");
   await db.Ado.CommitTranAsync();
  }catch{await db.Ado.RollbackTranAsync();throw;}
 }
}
