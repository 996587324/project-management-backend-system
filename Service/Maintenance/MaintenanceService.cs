using Model.Maintenance;
using SqlSugar;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Hosting;
namespace Service;
public sealed partial class MaintenanceService(SqlSugarScope scope,IWebHostEnvironment environment)
{
 private ISqlSugarClient Db => scope.GetConnection("calmadmin").CopyNew();
 private string PackageDirectory => Path.Combine(environment.ContentRootPath,"App_Data","MaintenancePackages");
 public static string Digest(string value)=>Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(value)));
 public static void Initialize(ISqlSugarClient db)=>db.CodeFirst.InitTables(typeof(MaintenanceTerminal),typeof(MaintenanceRelease),typeof(MaintenanceTask),typeof(MaintenanceTarget),typeof(MaintenanceDeploymentPolicy),typeof(MaintenanceInstallPermit),typeof(MaintenanceApproval),typeof(MaintenanceAudit));
 private static string Required(string value,int max) => !string.IsNullOrWhiteSpace(value)&&value.Trim().Length<=max&&!value.Any(char.IsControl)?value.Trim():throw new ArgumentException("字段为空或超过长度限制");
 public async Task<object> Terminals() {using var db=Db; return await db.Queryable<MaintenanceTerminal>().Select(x=>new {x.Id,x.DeviceId,x.Name,x.LineCode,x.ProcessCode,x.StationCode,x.CurrentVersion,x.Locked,x.Enabled,x.LastHeartbeatUtc,x.ProductionStatus}).ToListAsync();}
 public async Task<object> CreateTerminal(TerminalInput input)
 {
  using var db=Db;
  var code=Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
  var t=new MaintenanceTerminal{Name=Required(input.Name,128),LineCode=Required(input.LineCode,64),ProcessCode=Required(input.ProcessCode,64),StationCode=Required(input.StationCode,64),RegistrationDigest=Digest(code),RegistrationExpiresUtc=DateTime.UtcNow.AddMinutes(30)};
  t.Id=await db.Insertable(t).ExecuteReturnBigIdentityAsync();
  return new {t.DeviceId,RegistrationCode=code,t.RegistrationExpiresUtc};
 }
 public async Task<object> Register(string deviceId,RegisterInput input)
 {
  if(input.AppId!="static-seal-detect")throw new ArgumentException("软件标识不匹配");
  using var db=Db;
  var secret=Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
  var digest=Digest(input.RegistrationCode);
  var credentialDigest=Digest(secret);
  if(await db.Updateable<MaintenanceTerminal>().SetColumns(t=>new MaintenanceTerminal {CredentialDigest=credentialDigest,RegistrationDigest=""})
   .Where(t=>t.DeviceId==deviceId&&t.RegistrationDigest==digest&&t.RegistrationExpiresUtc>DateTime.UtcNow&&t.Enabled).ExecuteCommandAsync()!=1)throw new UnauthorizedAccessException("注册码无效或已使用");
  return new {DeviceId=deviceId,Credential=secret,HeartbeatSeconds=30};
 }
 public async Task<MaintenanceTerminal> Authenticate(string deviceId,string credential)
 {
  using var db=Db;
  var digest=Digest(credential);
  return await db.Queryable<MaintenanceTerminal>().FirstAsync(x=>x.DeviceId==deviceId&&x.CredentialDigest==digest&&x.Enabled)??throw new UnauthorizedAccessException("设备凭据无效");
 }
 public async Task Beat(MaintenanceTerminal terminal,HeartbeatInput input)
 {
  using var db=Db;
  var boot=Required(input.BootId,64);
  var version=Required(input.CurrentVersion,64);
  var status=Required(input.ProductionStatus,32);
  if(input.Seq<0)throw new ArgumentException("心跳序号无效");
  await db.Updateable<MaintenanceTerminal>().SetColumns(t=>new MaintenanceTerminal{BootId=boot,LastSeq=input.Seq,CurrentVersion=version,ProductionStatus=status,LastHeartbeatUtc=DateTime.UtcNow})
   .Where(t=>t.Id==terminal.Id&&(t.BootId!=input.BootId||t.LastSeq<input.Seq)).ExecuteCommandAsync();
 }
 public async Task<object> Releases(){using var db=Db;return await db.Queryable<MaintenanceRelease>().OrderBy(x=>x.Id,OrderByType.Desc).ToListAsync();}
 public async Task<long> Upload(Stream source,string version,string notes,CancellationToken ct)
 {
  if(!Version.TryParse(version,out _))throw new ArgumentException("版本请使用例如 1.2.0");
  using var db=Db;
  if(await db.Queryable<MaintenanceRelease>().AnyAsync(x=>x.Version==version))throw new ArgumentException("版本已存在");
  var release=new MaintenanceRelease{Version=version,Notes=Required(notes,2000),StorageKey=Guid.NewGuid().ToString("N")};
  Directory.CreateDirectory(PackageDirectory);
  var file=Path.Combine(PackageDirectory,release.StorageKey);
  try {
   using(var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
   {
    await using var output=new FileStream(file,FileMode.CreateNew,FileAccess.Write,FileShare.None);
    var buffer=new byte[81920];int count;
    while((count=await source.ReadAsync(buffer,ct))>0){release.SizeBytes+=count;if(release.SizeBytes>536870912)throw new ArgumentException("包超过 512MB");hash.AppendData(buffer,0,count);await output.WriteAsync(buffer.AsMemory(0,count),ct);}
    release.Sha256=Convert.ToHexString(hash.GetHashAndReset());
   }
   if(release.SizeBytes==0)throw new ArgumentException("文件为空");
   return await db.Insertable(release).ExecuteReturnBigIdentityAsync();
  }catch {File.Delete(file);throw;}
 }
 public async Task<object> Tasks(){using var db=Db;return await db.Queryable<MaintenanceTask>().OrderBy(x=>x.Id,OrderByType.Desc).ToListAsync();}
 public async Task<object> Targets(long taskId){using var db=Db;return await db.Queryable<MaintenanceTarget>().Where(t=>t.TaskId==taskId).ToListAsync();}
 public async Task<long> CreateTask(TaskInput input)
 {
  using var db=Db;
  if(input.TerminalIds is null||input.TerminalIds.Length==0)throw new ArgumentException("请选择终端");
  var release=await db.Queryable<MaintenanceRelease>().InSingleAsync(input.ReleaseId)??throw new ArgumentException("版本不存在");
  var terms=await db.Queryable<MaintenanceTerminal>().Where(t=>input.TerminalIds.Contains(t.Id)).ToListAsync();
  if(terms.Count!=input.TerminalIds.Distinct().Count()||terms.Any(t=>!t.Enabled||t.Locked))throw new ArgumentException("含不存在、停用或锁定终端");
  if(terms.Any(t=>!string.IsNullOrEmpty(t.CurrentVersion)&&(!Version.TryParse(t.CurrentVersion,out var current)||current>=Version.Parse(release.Version))))throw new ArgumentException("含版本不明确或已达到目标的终端");
  await db.Ado.BeginTranAsync();
  try {
   var task=new MaintenanceTask{Name=Required(input.Name,128),ReleaseId=input.ReleaseId};
   task.Id=await db.Insertable(task).ExecuteReturnBigIdentityAsync();
   await db.Insertable(terms.Select(t=>new MaintenanceTarget{TaskId=task.Id,TerminalId=t.Id}).ToArray()).ExecuteCommandAsync();
   await db.Ado.CommitTranAsync();return task.Id;
  }catch {await db.Ado.RollbackTranAsync();throw;}
 }
 public async Task<object> Check(MaintenanceTerminal terminal)
 {
  using var db=Db;
  var task=await db.Queryable<MaintenanceTarget>().InnerJoin<MaintenanceTask>((t,m)=>t.TaskId==m.Id)
   .Where((t,m)=>t.TerminalId==terminal.Id&&m.State=="published"&&t.State!="succeeded"&&t.State!="rolledBack").OrderBy((t,m)=>m.Id).Select((t,m)=>new {Target=t,Task=m}).FirstAsync();
  if(task==null||terminal.Locked)return new {UpdateAvailable=false};
  var release=await db.Queryable<MaintenanceRelease>().InSingleAsync(task.Task.ReleaseId);
  var policy=await db.Queryable<MaintenanceDeploymentPolicy>().InSingleAsync(task.Task.Id);
  return new {WindowStart=policy?.WindowStartUtc,WindowEnd=policy?.WindowEndUtc,UpdateAvailable=true,TaskId=task.Task.Id,AttemptId=task.Target.Id,ReleaseId=release.Id,AppId="static-seal-detect",release.Version,Policy="optional",InstallMode="operatorConfirm",PackageUrl=$"/api/v1/devices/{terminal.DeviceId}/updates/{task.Task.Id}/download",release.Sha256,release.SizeBytes,ReleaseNotes=release.Notes,RequireInstallPermit=true};
 }
 public async Task<(string Path,string Version)> Download(MaintenanceTerminal terminal,long taskId)
 {
  using var db=Db;
  if(terminal.Locked||!await db.Queryable<MaintenanceTarget>().AnyAsync(t=>t.TerminalId==terminal.Id&&t.TaskId==taskId))throw new UnauthorizedAccessException("没有下载权限");
  var task=await db.Queryable<MaintenanceTask>().InSingleAsync(taskId);
  if(task?.State!="published")throw new ArgumentException("任务未发布或已暂停");
  var release=await db.Queryable<MaintenanceRelease>().InSingleAsync(task.ReleaseId);
  return (Path.Combine(PackageDirectory,release.StorageKey),release.Version);
 }
}
