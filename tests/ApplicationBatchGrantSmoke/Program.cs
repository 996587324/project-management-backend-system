using System.Security.Claims;
using Interface;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;
using Model.Other;
using Model.SystemApplications;
using Model.User;
using Service;
using SqlSugar;
var name="CodexBatchGrant_"+Guid.NewGuid().ToString("N");var server=@"Server=(localdb)\MSSQLLocalDB;Integrated Security=true;Encrypt=false;Connect Timeout=15";
await using var master=new SqlConnection(new SqlConnectionStringBuilder(server){InitialCatalog="master"}.ConnectionString);await master.OpenAsync();await new SqlCommand($"CREATE DATABASE [{name}]",master).ExecuteNonQueryAsync();
try {
 Console.WriteLine("STEP database created");
 using var scope=new SqlSugarScope(new ConnectionConfig{ConfigId="calmadmin",DbType=SqlSugar.DbType.SqlServer,InitKeyType=InitKeyType.Attribute,IsAutoCloseConnection=true,ConnectionString=new SqlConnectionStringBuilder(server){InitialCatalog=name}.ConnectionString});
 await new SystemDatabaseInitializer(scope,LoggerFactory.Create(_=>{}).CreateLogger<SystemDatabaseInitializer>()).InitializeAsync(default);var db=scope.GetConnectionScope("calmadmin");Console.WriteLine("STEP initialized");
 foreach(var id in new[]{"batch-admin","one","two"})await db.Insertable(new SysUserInfo{UserId=id,UserName=id,Password="test",Enabled=true,Roles="R_USER",CreateTime=DateTime.Now}).ExecuteCommandAsync();
 await db.Insertable(new SysPlatformAdministratorEntity{UserId="batch-admin"}).ExecuteCommandAsync();await db.Insertable(new SysPortalSessionEntity{SessionId="batch-session",UserId="batch-admin",ExpiresAtUtc=DateTime.UtcNow.AddHours(1)}).ExecuteCommandAsync();
 var principal=new ClaimsPrincipal(new ClaimsIdentity(new[]{new Claim("Id","batch-admin"),new Claim("SessionId","batch-session")},"test"));
 var service=new SystemApplicationService(scope,new ConstantOptions<JWTTokenOptions>(new()));
 Console.WriteLine("STEP seed grants");
 await service.SaveGrantAsync(principal,new(){AppCode="A",UserId="one",Enabled=true,Permissions=["old"],McpScopes=["old.read"],LineCodes=["line1"]});
 await service.SaveGrantAsync(principal,new(){AppCode="A",UserId="two",Enabled=false,Permissions=["other"],AllResources=true});
 var request=new ApplicationGrantBatchDto{UserIds=["one","two"],Confirm=true,Grant=new(){AppCode="A",Permissions=["new"],McpScopes=["new.read"]}};
 Console.WriteLine("STEP batch start");
 Check(await service.SaveGrantsAsync(principal,request)==2,"batch count");
 var one=(await service.GetGrantsAsync(principal,"one")).Single();var two=(await service.GetGrantsAsync(principal,"two")).Single();
 Check(one.Permissions.Contains("old")&&one.Permissions.Contains("new")&&one.McpScopes.Contains("old.read")&&one.McpScopes.Contains("new.read"),"append retains permissions and scopes");
 Check(one.Enabled&&!two.Enabled&&two.AllResources,"switches keep individual values");
 request.Mode="Replace";request.Enabled=true;request.AllResources=false;await service.SaveGrantsAsync(principal,request);
 one=(await service.GetGrantsAsync(principal,"one")).Single();two=(await service.GetGrantsAsync(principal,"two")).Single();Check(one.Permissions.SequenceEqual(new[]{"new"})&&one.LineCodes.Count==0&&two.Enabled&&!two.AllResources,"replace and explicit switches");
 request.Mode="Append";request.UserIds=["one","missing-user"];request.Grant.Permissions=["rollback"];
 try{await service.SaveGrantsAsync(principal,request);throw new Exception("unexpected success");}catch(UnauthorizedAccessException){}catch(ArgumentException){}
 Check(!(await service.GetGrantsAsync(principal,"one")).Single().Permissions.Contains("rollback"),"invalid account rolls entire batch back");
 request.UserIds=["one"];request.Confirm=false;try{await service.SaveGrantsAsync(principal,request);throw new Exception("unexpected confirmation bypass");}catch(ArgumentException){Check(true,"explicit confirmation required");}
 var userPrincipal=new ClaimsPrincipal(new ClaimsIdentity(new[]{new Claim("Id","one"),new Claim("SessionId","ordinary")},"test"));await db.Insertable(new SysPortalSessionEntity{SessionId="ordinary",UserId="one",ExpiresAtUtc=DateTime.UtcNow.AddHours(1)}).ExecuteCommandAsync();request.Confirm=true;
 try{await service.SaveGrantsAsync(userPrincipal,request);throw new Exception("unexpected privilege");}catch(UnauthorizedAccessException){Check(true,"non-admin denied");}
}finally{SqlConnection.ClearAllPools();await new SqlCommand($"ALTER DATABASE [{name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{name}]",master).ExecuteNonQueryAsync();}
static void Check(bool ok,string message){if(!ok)throw new Exception(message);Console.WriteLine("PASS "+message);}
sealed class ConstantOptions<T>(T value):IOptionsMonitor<T>{public T CurrentValue=>value;public T Get(string? name)=>value;public IDisposable? OnChange(Action<T,string?> listener)=>null;}
