using Model.Maintenance;
using SqlSugar;
namespace Service;
public sealed partial class MaintenanceService
{
 // SQL Server application lock is scoped to the transaction, including multiple backend processes.
 private static async Task Lock(ISqlSugarClient db)
 {
  await db.Ado.BeginTranAsync();
  await db.Ado.ExecuteCommandAsync("DECLARE @r int; EXEC @r=sys.sp_getapplock @Resource=N'MaintenanceDeployment',@LockMode='Exclusive',@LockOwner='Transaction',@LockTimeout=10000; IF @r<0 THROW 51000,N'更新调度繁忙，请重试',1;");
 }
 public async Task<object?> Deployment(long id)
 {
  using var db=Db;
  return await db.Queryable<MaintenanceDeploymentPolicy>().InSingleAsync(id);
 }
 public async Task ConfigureDeployment(long id,DeploymentInput input,string actor = "system")
 {
  if(input.WindowStart>=input.WindowEnd||input.WindowEnd<=DateTimeOffset.UtcNow||
    input.BatchSize is <1 or >1000||input.MaxParallel is <1 or >100||
    input.PerLineParallel<1||input.PerLineParallel>input.MaxParallel)throw new ArgumentException("维护窗口或批次并发设置不正确");
  using var db=Db;
  await Lock(db);
  try{
   var task=await db.Queryable<MaintenanceTask>().InSingleAsync(id);
   if(task?.State!="draft")throw new ArgumentException("只能配置草稿任务");
   var row=await db.Queryable<MaintenanceDeploymentPolicy>().InSingleAsync(id);
   var next=new MaintenanceDeploymentPolicy{TaskId=id,WindowStartUtc=input.WindowStart.UtcDateTime,WindowEndUtc=input.WindowEnd.UtcDateTime,
    BatchSize=input.BatchSize,MaxParallel=input.MaxParallel,PerLineParallel=input.PerLineParallel,Revision=(row?.Revision??0)+1};
   if(row==null)await db.Insertable(next).ExecuteCommandAsync();else await db.Updateable(next).ExecuteCommandAsync();
   await Audit(db,id,actor,"configure","更新维护窗口和批次策略");
   await db.Ado.CommitTranAsync();
  }catch{await db.Ado.RollbackTranAsync();throw;}
 }
 public async Task ChangeState(long id,string state,string actor = "system")
 {
  if(state is not ("published" or "paused" or "withdrawn"))throw new ArgumentException("状态无效");
  using var db=Db;
  await Lock(db);
  try{
   var task=await db.Queryable<MaintenanceTask>().InSingleAsync(id)??throw new ArgumentException("任务不存在");
   if(task.State=="withdrawn")throw new ArgumentException("已撤回任务不能恢复");
   if(state=="published"){
    if(task.State is not ("approved" or "paused" or "published"))throw new ArgumentException("请先提交审核并获得批准");
    await RequireApproval(db,id);
    var policy=await db.Queryable<MaintenanceDeploymentPolicy>().InSingleAsync(id)??throw new ArgumentException("请先配置维护窗口和批次");
    if(policy.WindowEndUtc<=DateTime.UtcNow)throw new ArgumentException("维护窗口已结束");
    var ids=await db.Queryable<MaintenanceTarget>().Where(t=>t.TaskId==id).Select(t=>t.TerminalId).ToListAsync();
    if(await db.Queryable<MaintenanceTarget>().InnerJoin<MaintenanceTask>((t,m)=>t.TaskId==m.Id)
     .Where((t,m)=>t.TaskId!=id&&ids.Contains(t.TerminalId)&&(m.State=="published"||m.State=="paused")&&t.State!="succeeded"&&t.State!="rolledBack"&&t.State!="reconciled").AnyAsync())
     throw new ArgumentException("终端有其他活动任务，请先处理冲突");
   }
   await db.Updateable<MaintenanceTask>().SetColumns(t=>t.State==state).Where(t=>t.Id==id).ExecuteCommandAsync();
   await Audit(db,id,actor,state,"任务状态变更");
   await db.Ado.CommitTranAsync();
  }catch{await db.Ado.RollbackTranAsync();throw;}
 }
 public async Task ReleaseBatch(long id,string actor = "system")
 {
  using var db=Db;
  await Lock(db);
  try{
   var task=await db.Queryable<MaintenanceTask>().InSingleAsync(id);
   if(task?.State!="published")throw new ArgumentException("请先发布或恢复任务");
   var policy=await db.Queryable<MaintenanceDeploymentPolicy>().InSingleAsync(id)??throw new ArgumentException("未配置批次");
   if(policy.WindowEndUtc<=DateTime.UtcNow)throw new ArgumentException("维护窗口已结束");
   await RequireApproval(db,id);
   var targets=await db.Queryable<MaintenanceTarget>().Where(t=>t.TaskId==id).OrderBy(t=>t.Id).ToListAsync();
   if(targets.Take(policy.ReleasedCount).Any(t=>t.State!="succeeded"&&t.State!="rolledBack"&&t.State!="reconciled"))throw new ArgumentException("当前批次尚未全部完成");
   if(targets.Take(policy.ReleasedCount).Any(t=>t.State=="rolledBack"))throw new ArgumentException("前批次已回滚，请先核实，不可扩大范围");
   if(policy.ReleasedCount>=targets.Count)throw new ArgumentException("全部批次已放行");
   policy.ReleasedCount=Math.Min(targets.Count,policy.ReleasedCount+policy.BatchSize);
   policy.Revision++;
   await db.Updateable(policy).ExecuteCommandAsync();
   await Audit(db,id,actor,"releaseBatch",$"累计放行 {policy.ReleasedCount} 台");
   await db.Ado.CommitTranAsync();
  }catch{await db.Ado.RollbackTranAsync();throw;}
 }
 public async Task<object> Permit(MaintenanceTerminal identity,long taskId,PermitInput input)
 {
  var request=Required(input.RequestId,64);
  using var db=Db;
  await Lock(db);
  try{
   var terminal=await db.Queryable<MaintenanceTerminal>().InSingleAsync(identity.Id);
   var task=await db.Queryable<MaintenanceTask>().InSingleAsync(taskId);
   var target=await db.Queryable<MaintenanceTarget>().FirstAsync(t=>t.Id==input.AttemptId&&t.TaskId==taskId&&t.TerminalId==identity.Id);
   if(target==null)throw new UnauthorizedAccessException("不属于当前终端的更新任务");
   if(task?.State!="published"||!terminal.Enabled||terminal.Locked)throw new ArgumentException("任务已暂停、撤回或终端不可更新");
   await RequireApproval(db,taskId);
   var policy=await db.Queryable<MaintenanceDeploymentPolicy>().InSingleAsync(taskId)??throw new ArgumentException("未配置更新策略");
   var now=DateTime.UtcNow;
   if(now<policy.WindowStartUtc||now>=policy.WindowEndUtc)throw new ArgumentException("不在维护窗口");
   var released=await db.Queryable<MaintenanceTarget>().Where(t=>t.TaskId==taskId).OrderBy(t=>t.Id).Take(policy.ReleasedCount).Select(t=>t.Id).ToListAsync();
   if(policy.ReleasedCount==0||!released.Contains(target.Id))throw new ArgumentException("当前终端所在批次尚未放行");
   var release=await db.Queryable<MaintenanceRelease>().InSingleAsync(task.ReleaseId);
   if(input.ReleaseId!=release.Id||!string.Equals(input.Sha256,release.Sha256,StringComparison.OrdinalIgnoreCase))throw new ArgumentException("版本或包摘要不匹配");
   if(!input.LocalReady||Math.Abs((DateTimeOffset.UtcNow-input.ObservedAt).TotalSeconds)>30||
      terminal.LastHeartbeatUtc==null||terminal.LastHeartbeatUtc<now.AddSeconds(-90)||terminal.ProductionStatus!="idle")
      throw new ArgumentException("本地未准备好、时钟偏差或最新心跳未显示空闲");
   if(terminal.CurrentVersion!=input.CurrentVersion||!Version.TryParse(input.CurrentVersion,out var version)||version>=Version.Parse(release.Version))
      throw new ArgumentException("实际版本不匹配或不允许降级");
   var old=await db.Queryable<MaintenanceInstallPermit>().FirstAsync(p=>p.TargetId==target.Id&&p.RequestId==request);
   if(old!=null){
    if(!old.Occupied||old.ExpiresUtc<=now)throw new ArgumentException("原许可已过期或已结束，不得重放");
    await db.Ado.CommitTranAsync();return new {PermitId=old.Id,ExpiresAt=old.ExpiresUtc,AttemptId=target.Id,release.Sha256};
   }
   if(target.State!="downloaded")throw new ArgumentException("请先完成下载并上报 downloaded");
   // Expiry never frees a slot automatically: disconnected installing machines require reconciliation.
   if(await db.Queryable<MaintenanceInstallPermit>().AnyAsync(p=>p.TerminalId==identity.Id&&p.Occupied))throw new ArgumentException("终端存在未结束的安装许可");
   if(await db.Queryable<MaintenanceInstallPermit>().Where(p=>p.Occupied&&p.TaskId==taskId).CountAsync()>=policy.MaxParallel||
      await db.Queryable<MaintenanceInstallPermit>().Where(p=>p.Occupied&&p.LineCode==terminal.LineCode).CountAsync()>=policy.PerLineParallel)
      throw new ArgumentException("达到任务或线体并发上限");
   var permit=new MaintenanceInstallPermit{TargetId=target.Id,TaskId=taskId,TerminalId=identity.Id,RequestId=request,LineCode=terminal.LineCode,
    IssuedUtc=now,ExpiresUtc=new[]{now.AddSeconds(60),policy.WindowEndUtc}.Min()};
   permit.Id=await db.Insertable(permit).ExecuteReturnBigIdentityAsync();
   await Audit(db,taskId,"device:"+terminal.DeviceId,"permit",$"permit={permit.Id}; target={target.Id}");
   await db.Updateable<MaintenanceTarget>().SetColumns(t=>new MaintenanceTarget{State="permitted",UpdatedUtc=now}).Where(t=>t.Id==target.Id).ExecuteCommandAsync();
   await db.Ado.CommitTranAsync();return new {PermitId=permit.Id,ExpiresAt=permit.ExpiresUtc,AttemptId=target.Id,release.Sha256};
  }catch{await db.Ado.RollbackTranAsync();throw;}
 }
 public async Task Result(MaintenanceTerminal terminal,ResultInput input)
 {
  var actual=Required(input.ActualVersion,64);
  using var db=Db;
  await Lock(db);
  try{
   var target=await db.Queryable<MaintenanceTarget>().FirstAsync(t=>t.Id==input.AttemptId&&t.TaskId==input.TaskId&&t.TerminalId==terminal.Id)??throw new UnauthorizedAccessException("没有当前尝试的权限");
   if(input.Seq<0)throw new ArgumentException("回执序号无效");
   if(input.Seq<=target.Seq){await db.Ado.CommitTranAsync();return;}
   var allowed=target.State switch{
    "pending"=>new[]{"acknowledged","downloading","downloaded","failed"},
    "acknowledged"=>new[]{"downloading","downloaded","failed"},
    "downloading"=>new[]{"downloaded","failed"},
    "downloaded"=>new[]{"failed"},
    "permitted"=>new[]{"installing","failed","unknown"},
    "installing"=>new[]{"verifying","rolledBack","rollbackFailed","unknown"},
    "verifying"=>new[]{"succeeded","rolledBack","rollbackFailed","unknown"},
    _=>Array.Empty<string>()
   };
   if(input.Status!=target.State&&!allowed.Contains(input.Status))throw new ArgumentException("非法更新状态迁移");
   var task=await db.Queryable<MaintenanceTask>().InSingleAsync(input.TaskId);
   var release=await db.Queryable<MaintenanceRelease>().InSingleAsync(task.ReleaseId);
   if(input.Status=="succeeded"&&actual!=release.Version)throw new ArgumentException("成功回执版本与目标不一致");
   if(input.Status=="installing"){
    var permit=await db.Queryable<MaintenanceInstallPermit>().FirstAsync(p=>p.TargetId==target.Id&&p.Occupied);
    if(permit==null||permit.ExpiresUtc<=DateTime.UtcNow)throw new ArgumentException("安装许可已过期");
   }
   await Audit(db,input.TaskId,"device:"+terminal.DeviceId,"result",$"target={target.Id}; seq={input.Seq}; state={Required(input.Status,32)}; version={actual}");
   await db.Updateable<MaintenanceTarget>().SetColumns(t=>new MaintenanceTarget{State=input.Status,Seq=input.Seq,UpdatedUtc=DateTime.UtcNow,ActualVersion=actual}).Where(t=>t.Id==target.Id).ExecuteCommandAsync();
   if(input.Status is "succeeded" or "rolledBack"){
    await db.Updateable<MaintenanceInstallPermit>().SetColumns(p=>new MaintenanceInstallPermit{Occupied=false,ClosedUtc=DateTime.UtcNow}).Where(p=>p.TargetId==target.Id&&p.Occupied).ExecuteCommandAsync();
   }
   if(input.Status is "failed" or "rolledBack" or "rollbackFailed" or "unknown")
    await db.Updateable<MaintenanceTask>().SetColumns(t=>t.State=="paused").Where(t=>t.Id==input.TaskId&&t.State=="published").ExecuteCommandAsync();
   await db.Ado.CommitTranAsync();
  }catch{await db.Ado.RollbackTranAsync();throw;}
 }
}
