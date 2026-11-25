using System.Reflection;
using System.Text.Json;
using Interface;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;
using Model.SystemApplications;
using Model.User;
using Model.WorkTasks;
using Service;
using SqlSugar;
var name="CodexMemberPicker_"+Guid.NewGuid().ToString("N");var server=@"Server=(localdb)\MSSQLLocalDB;Integrated Security=true;Encrypt=false;Connect Timeout=15";
await using var master=new SqlConnection(new SqlConnectionStringBuilder(server){InitialCatalog="master"}.ConnectionString);await master.OpenAsync();await new SqlCommand($"CREATE DATABASE [{name}]",master).ExecuteNonQueryAsync();
try {
 using var scope=new SqlSugarScope(new ConnectionConfig{ConfigId="calmadmin",DbType=SqlSugar.DbType.SqlServer,InitKeyType=InitKeyType.Attribute,IsAutoCloseConnection=true,ConnectionString=new SqlConnectionStringBuilder(server){InitialCatalog=name}.ConnectionString});
 await new SystemDatabaseInitializer(scope,LoggerFactory.Create(_=>{}).CreateLogger<SystemDatabaseInitializer>()).InitializeAsync(default);var db=scope.GetConnectionScope("calmadmin");var init=new WorkTaskInitializer(scope);await init.InitializeAsync(default);
 foreach(var id in new[]{"manager","new-user","no-access","disabled"}) {await db.Insertable(new SysUserInfo{UserId=id,UserName=id,NickName=id,Password="test",Enabled=id!="disabled",Roles="R_USER",CreateTime=DateTime.Now}).ExecuteCommandAsync();if(id!="no-access")await db.Insertable(new SysUserApplicationEntity{AppCode="A",UserId=id,Enabled=true,PermissionsJson="[]",McpScopesJson="[]",UpdateTime=DateTime.Now}).ExecuteCommandAsync();}
 await db.Insertable(new[]{new WorkGroup{Id="g",Name="group"},new WorkGroup{Id="outside",Name="outside"}}).ExecuteCommandAsync();
 await db.Insertable(new WorkGrant{UserId="manager",Role="work-admin",Scope="Group",TargetId="g"}).ExecuteCommandAsync();
 var service=new WorkTaskService(scope,init,DispatchProxy.Create<ISystemApplicationService,Probe>(),Options.Create(new WorkTaskOptions()));
 var actor=new WorkActor(new ApplicationAccessContext{UserId="manager",AppCode="A"});
 async Task<JsonElement> Page()=>JsonSerializer.SerializeToElement(await service.CandidatesAsync(actor,new(){Purpose="member",GroupId="g",Size=100}),WorkTaskJson.Options);
 var rows=(await Page()).GetProperty("records").EnumerateArray().ToList();
 Check(rows.Any(x=>x.GetProperty("value").GetString()=="new-user"&&!x.GetProperty("disabled").GetBoolean()),"group admin can select user before membership exists");
 Check(rows.Any(x=>x.GetProperty("value").GetString()=="no-access"&&x.GetProperty("disabled").GetBoolean()),"missing application access visible with disabled reason");
 Check(rows.All(x=>x.GetProperty("value").GetString()!="disabled"),"disabled system user excluded");
 await service.SaveMemberAsync(actor,new WorkMember{GroupId="g",UserId="new-user"});Check(await db.Queryable<WorkMember>().AnyAsync(x=>x.GroupId=="g"&&x.UserId=="new-user"&&x.Enabled),"new user actually added");
 try{await service.CandidatesAsync(actor,new(){Purpose="member",GroupId="outside"});throw new Exception("unexpected access");}catch(UnauthorizedAccessException){Check(true,"outside group denied");}
 try{await service.SaveMemberAsync(actor,new WorkMember{GroupId="g",UserId="no-access"});throw new Exception("unexpected save");}catch(ArgumentException){Check(true,"application access required on save");}
 await db.Insertable(new SysUserApplicationEntity{AppCode="A",UserId="no-access",Enabled=true,PermissionsJson="[]",McpScopesJson="[]",UpdateTime=DateTime.Now}).ExecuteCommandAsync();
 Check((await Page()).GetProperty("records").EnumerateArray().Any(x=>x.GetProperty("value").GetString()=="no-access"&&!x.GetProperty("disabled").GetBoolean()),"new application access reflected without restart");
}finally{SqlConnection.ClearAllPools();await new SqlCommand($"ALTER DATABASE [{name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{name}]",master).ExecuteNonQueryAsync();}
static void Check(bool ok,string message){if(!ok)throw new Exception(message);Console.WriteLine("PASS "+message);}
public class Probe:DispatchProxy{protected override object? Invoke(MethodInfo? method,object?[]? args)=>throw new NotSupportedException();}
