using SqlSugar;
using Service;
using Model.Maintenance;
using Microsoft.Data.SqlClient;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.FileProviders;
var clock = new BoardClock();
var monitor = new BoardMonitor(clock);
var access = new Model.SystemApplications.ApplicationAccessContext {AppCode="A",UserId="viewer",Permissions=["ProcessBoard"]};
var beat = new BoardBeat(Guid.NewGuid(),"process","W1","ok",false,null);
monitor.Beat(access,beat);
try { monitor.Beat(access,beat with {Kind="device"}); throw new Exception("permission"); } catch(UnauthorizedAccessException){}
try { monitor.Refresh("B",beat.Id); throw new Exception("cross app"); } catch(ArgumentException){}
monitor.Refresh("A",beat.Id);
if(monitor.Beat(access,beat with {Editing=true})!=null) throw new Exception("editing");
var cmd=monitor.Beat(access,beat) ?? throw new Exception("missing command");
if(monitor.Beat(access,beat with {Ack=cmd})!=null) throw new Exception("ack");
monitor.Refresh("A",beat.Id);
clock.Advance();
try { monitor.Refresh("A",beat.Id); throw new Exception("offline"); } catch(ArgumentException){}
if(monitor.Beat(access,beat)!=null) throw new Exception("expired");
monitor.Beat(new Model.SystemApplications.ApplicationAccessContext {AppCode="A",UserId="viewer",Permissions=["ProductionDashboardDeviceCards"]},beat with {Kind="device",Id=Guid.NewGuid()});
Console.WriteLine("PASS board heartbeat, permissions, app isolation, editing, refresh, acknowledgement and timeout");
var name="CodexMaintenance_"+Guid.NewGuid().ToString("N");
var root=Path.Combine(Path.GetTempPath(),name);
var builder=new SqlConnectionStringBuilder(@"Server=(localdb)\MSSQLLocalDB;Integrated Security=true;Encrypt=false");
await using var master=new SqlConnection(builder.ConnectionString);await master.OpenAsync();
await new SqlCommand($"CREATE DATABASE [{name}]",master).ExecuteNonQueryAsync();
builder.InitialCatalog=name;
try{
using var scope=new SqlSugarScope(new ConnectionConfig{ConfigId="calmadmin",DbType=SqlSugar.DbType.SqlServer,InitKeyType=InitKeyType.Attribute,IsAutoCloseConnection=true,ConnectionString=builder.ConnectionString});
var db=scope.GetConnectionScope("calmadmin");
db.CodeFirst.InitTables(typeof(MaintenanceTerminal),typeof(MaintenanceRelease),typeof(MaintenanceTask),typeof(MaintenanceTarget));
MaintenanceService.Initialize(db);MaintenanceService.Initialize(db);
var service=new MaintenanceService(scope,new Host{ContentRootPath=root});
var registration=System.Text.Json.JsonSerializer.SerializeToElement(await service.CreateTerminal(new("工位1","W1","静密封","01")));
var id=registration.GetProperty("DeviceId").GetString();
var code=registration.GetProperty("RegistrationCode").GetString();
var auth=System.Text.Json.JsonSerializer.SerializeToElement(await service.Register(id,new(code,"static-seal-detect")));
var terminal=await service.Authenticate(id,auth.GetProperty("Credential").GetString());
await service.Beat(terminal,new("boot",1,"1.0.0","idle"));
await service.Beat(terminal,new("boot",0,"0.1.0","running"));
terminal=await db.Queryable<MaintenanceTerminal>().InSingleAsync(terminal.Id);
if(terminal.CurrentVersion!="1.0.0")throw new Exception("old heartbeat overwrote state");
try{await service.Register(id,new(code,"static-seal-detect"));throw new Exception("reused code");}catch(UnauthorizedAccessException){}
using var bytes=new MemoryStream(new byte[]{80,75,1,2});
var release=await service.Upload(bytes,"1.1.0","测试",default);
var task=await service.CreateTask(new("test",release,new[]{terminal.Id}));
await service.ConfigureDeployment(task,new(DateTimeOffset.UtcNow.AddMinutes(-1),DateTimeOffset.UtcNow.AddHours(1),1,2,1));
if((await db.Queryable<MaintenanceTask>().InSingleAsync(task)).State=="draft"){
 await service.Submit(task,"operator");
 try{await service.Review(task,"operator",true,"自己审核");throw new Exception("self approval");}catch(ArgumentException){}
 await service.Review(task,"reviewer",true,"已核实版本与名单");
}
await service.ChangeState(task,"published","operator");
await service.ReleaseBatch(task);
var check=System.Text.Json.JsonSerializer.SerializeToElement(await service.Check(terminal));
if(!check.GetProperty("UpdateAvailable").GetBoolean())throw new Exception("missing task");
var download=await service.Download(terminal,task);
if(!File.Exists(download.Path))throw new Exception("missing package");
var attempt=await db.Queryable<MaintenanceTarget>().FirstAsync(t=>t.TaskId==task);
await service.Result(terminal,new(task,attempt.Id,1,"downloaded","1.0.0"));
var digest=(await db.Queryable<MaintenanceRelease>().InSingleAsync(release)).Sha256;
var request=new PermitInput(attempt.Id,"req1",release,digest,"1.0.0",true,DateTimeOffset.UtcNow);
var permit=System.Text.Json.JsonSerializer.SerializeToElement(await service.Permit(terminal,task,request));
var again=System.Text.Json.JsonSerializer.SerializeToElement(await service.Permit(terminal,task,request));
if(permit.GetProperty("PermitId").GetInt64()!=again.GetProperty("PermitId").GetInt64())throw new Exception("not idempotent");
await service.ChangeState(task,"paused");
try{await service.Permit(terminal,task,request);throw new Exception("paused permit");}catch(ArgumentException){}
if((await db.Queryable<MaintenanceTask>().InSingleAsync(task)).State=="draft"){
 await service.Submit(task,"operator");
 try{await service.Review(task,"operator",true,"自己审核");throw new Exception("self approval");}catch(ArgumentException){}
 await service.Review(task,"reviewer",true,"已核实版本与名单");
}
await service.ChangeState(task,"published","operator");
await service.Result(terminal,new(task,attempt.Id,2,"installing","1.0.0"));
await service.Result(terminal,new(task,attempt.Id,3,"verifying","1.1.0"));
await service.Result(terminal,new(task,attempt.Id,4,"succeeded","1.1.0"));
await service.Result(terminal,new(task,attempt.Id,2,"downloaded","1.0.0"));
if(await db.Queryable<MaintenanceInstallPermit>().AnyAsync(p=>p.Occupied))throw new Exception("permit occupied after success");
if((await db.Queryable<MaintenanceTarget>().InSingleAsync(attempt.Id)).State!="succeeded")throw new Exception("old receipt regression");
var second=new MaintenanceTerminal{Name="工位2",DeviceId="test-second",LineCode="W1",ProcessCode="静密封",StationCode="02",CurrentVersion="1.0.0",LastHeartbeatUtc=DateTime.UtcNow,ProductionStatus="idle",RegistrationExpiresUtc=DateTime.UtcNow};
second.Id=await db.Insertable(second).ExecuteReturnBigIdentityAsync();
var parallelTask=await service.CreateTask(new("parallel",release,new[]{terminal.Id,second.Id}));
await service.ConfigureDeployment(parallelTask,new(DateTimeOffset.UtcNow.AddMinutes(-1),DateTimeOffset.UtcNow.AddHours(1),2,2,1));
await service.Submit(parallelTask,"operator");
await service.Review(parallelTask,"reviewer",true,"并发测试");
await service.ChangeState(parallelTask,"published");
await service.ReleaseBatch(parallelTask);
var pending=await db.Queryable<MaintenanceTarget>().Where(t=>t.TaskId==parallelTask).ToListAsync();
foreach(var t in pending)await service.Result(t.TerminalId==terminal.Id?terminal:second,new(parallelTask,t.Id,1,"downloaded","1.0.0"));
var successes=0;
await Task.WhenAll(pending.Select(async t=>{
 try {
  await service.Permit(t.TerminalId==terminal.Id?terminal:second,parallelTask,new(t.Id,"parallel",release,digest,"1.0.0",true,DateTimeOffset.UtcNow));
  Interlocked.Increment(ref successes);
 }catch(ArgumentException){}
}));
if(successes!=1)throw new Exception("line concurrency exceeded");
var occupied=await db.Queryable<MaintenanceInstallPermit>().FirstAsync(p=>p.TaskId==parallelTask&&p.Occupied);
await db.Updateable<MaintenanceInstallPermit>().SetColumns(p=>p.ExpiresUtc==DateTime.UtcNow.AddMinutes(-1)).Where(p=>p.Id==occupied.Id).ExecuteCommandAsync();
var loser=pending.First(t=>t.Id!=occupied.TargetId);
try{
 await service.Permit(loser.TerminalId==terminal.Id?terminal:second,parallelTask,new(loser.Id,"after-expiry",release,digest,"1.0.0",true,DateTimeOffset.UtcNow));
 throw new Exception("expired permit freed unsafe slot");
}catch(ArgumentException){}
await service.Result(occupied.TerminalId==terminal.Id?terminal:second,new(parallelTask,occupied.TargetId,2,"unknown","1.0.0"));
if((await db.Queryable<MaintenanceTask>().InSingleAsync(parallelTask)).State!="paused")throw new Exception("failure did not pause");
try{await service.Reconcile(parallelTask,new(occupied.Id,"1.0.0","核实",false),"operator");throw new Exception("unconfirmed reconciliation");}catch(ArgumentException){}
await db.Updateable<MaintenanceTerminal>().SetColumns(t=>new MaintenanceTerminal{LastHeartbeatUtc=DateTime.UtcNow,ProductionStatus="idle",CurrentVersion="1.0.0"}).Where(t=>t.Id==occupied.TerminalId).ExecuteCommandAsync();
await service.Reconcile(parallelTask,new(occupied.Id,"1.0.0","现场确认更新进程已停止，原版已恢复",true),"operator");
if((await db.Queryable<MaintenanceInstallPermit>().InSingleAsync(occupied.Id)).Occupied)throw new Exception("slot not released");
if((await db.Queryable<MaintenanceTarget>().InSingleAsync(occupied.TargetId)).State!="reconciled")throw new Exception("target not reconciled");
if(!await db.Queryable<MaintenanceAudit>().AnyAsync(a=>a.TaskId==parallelTask&&a.Action=="reconcile"&&a.ActorId=="operator"))throw new Exception("missing audit");
try{await service.Result(occupied.TerminalId==terminal.Id?terminal:second,new(parallelTask,occupied.TargetId,3,"installing","1.0.0"));throw new Exception("late state after reconcile");}catch(ArgumentException){}
var reviewTask=await service.CreateTask(new("review",release,new[]{terminal.Id}));
await service.ConfigureDeployment(reviewTask,new(DateTimeOffset.UtcNow.AddMinutes(-1),DateTimeOffset.UtcNow.AddHours(1),1,1,1));
try{await service.ChangeState(reviewTask,"published");throw new Exception("unapproved publication");}catch(ArgumentException){}
await service.Submit(reviewTask,"operator");
await service.Review(reviewTask,"reviewer",false,"需要调整批次");
if((await db.Queryable<MaintenanceTask>().InSingleAsync(reviewTask)).State!="draft")throw new Exception("reject did not return draft");
await service.Submit(reviewTask,"operator");
await service.Review(reviewTask,"reviewer",true,"复核通过");
await db.Updateable<MaintenanceDeploymentPolicy>().SetColumns(p=>p.MaxParallel==2).Where(p=>p.TaskId==reviewTask).ExecuteCommandAsync();
try{await service.ChangeState(reviewTask,"published");throw new Exception("altered policy passed approval");}catch(ArgumentException){}
var reviewAudit=await db.Queryable<MaintenanceAudit>().Where(a=>a.TaskId==reviewTask).ToListAsync();
if(!new[]{"submit","reject","approve"}.All(x=>reviewAudit.Any(a=>a.Action==x)))throw new Exception("incomplete review audit");
Console.WriteLine("PASS no unapproved publication, rejection returns draft, changed policy invalidates approval, review audit");
Console.WriteLine("PASS independent approval, reconciliation confirmation, healthy heartbeat, slot release, audit, late receipt blocked");
Console.WriteLine("PASS simultaneous same-line permits, expired lease retains slot, unknown result pauses task");
Console.WriteLine("PASS deployment policy, batch, permit idempotency, pause, installation sequence, slot release, receipt ordering");
var overview = System.Text.Json.JsonSerializer.SerializeToElement(await service.Overview());
if (overview.GetProperty("Counts").GetArrayLength()==0) throw new Exception("empty overview");
var report = System.Text.Json.JsonSerializer.SerializeToElement(await service.AuditPage(task,"submit",1));
if (report.GetProperty("Total").GetInt32()<1 || report.GetProperty("Rows").EnumerateArray().Any(r =>
    r.GetProperty("TaskId").GetInt64()!=task || r.GetProperty("Action").GetString()!="submit")) throw new Exception("audit filter");
Console.WriteLine("PASS overview and filtered audit");
await service.ChangeState(task,"withdrawn");
try{await service.Download(terminal,task);throw new Exception("withdrawn download");}catch(ArgumentException){}
Console.WriteLine("PASS initialization twice, nullable columns, registration, single-use credential, heartbeat ordering, release upload, task delivery, authorized download, withdrawal");
}finally{
SqlConnection.ClearAllPools();
await new SqlCommand($"ALTER DATABASE [{name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{name}]",master).ExecuteNonQueryAsync();
if(Directory.Exists(root))Directory.Delete(root,true);
}
class BoardClock : TimeProvider {
    private DateTimeOffset now = DateTimeOffset.UtcNow;
    public override DateTimeOffset GetUtcNow() => now;
    public void Advance() => now = now.AddSeconds(61);
}
class Host:IWebHostEnvironment{
public string ApplicationName{get;set;}="test";public string EnvironmentName{get;set;}="Test";public string ContentRootPath{get;set;}="";public IFileProvider ContentRootFileProvider{get;set;}=new NullFileProvider();public string WebRootPath{get;set;}="";public IFileProvider WebRootFileProvider{get;set;}=new NullFileProvider();
}
