using System.Reflection;
using System.Text.Json;
using Interface;
using Microsoft.Data.SqlClient;
using Microsoft.AspNetCore.Mvc;
using Model.EdgeGateway;
using Model.SystemApplications;
using Service;
using SqlSugar;
var name="CodexRealtimeHistory_"+Guid.NewGuid().ToString("N");var server=@"Server=(localdb)\MSSQLLocalDB;Integrated Security=true;Encrypt=false;Connect Timeout=15";
await using var master=new SqlConnection(new SqlConnectionStringBuilder(server){InitialCatalog="master"}.ConnectionString);await master.OpenAsync();await new SqlCommand($"CREATE DATABASE [{name}]",master).ExecuteNonQueryAsync();
try{
 using var scope=new SqlSugarScope(new ConnectionConfig{ConfigId="calmadmin",DbType=SqlSugar.DbType.SqlServer,InitKeyType=InitKeyType.Attribute,IsAutoCloseConnection=true,ConnectionString=new SqlConnectionStringBuilder(server){InitialCatalog=name}.ConnectionString});var db=scope.GetConnectionScope("calmadmin");
 var today=EdgeRealtimeReceiveHistory.Day(DateTime.UtcNow);DateTime Utc(DateTime day)=>new DateTimeOffset(day.AddHours(1),TimeSpan.FromHours(8)).UtcDateTime;
 Check(EdgeRealtimeReceiveHistory.Day(new DateTime(2026,11,2,16,0,0))==new DateTime(2026,11,3),"Beijing midnight boundary");
 await EdgeRealtimeReceiveHistory.EnsureAsync(db,today);await EdgeRealtimeReceiveHistory.EnsureAsync(db,today);
 EdgeRealtimeReceiveRecord Row(string device="device",DateTime? day=null)=>new(){Id=Guid.NewGuid().ToString("N"),TenantMark="tenant",DeviceMark=device,ModelMark="model",MessageId="duplicate",ReceivedAtUtc=Utc(day??today),PayloadJson="{\"actual\":1}",PayloadBytes=12};
 await EdgeRealtimeReceiveHistory.AppendAsync(db,Row());await EdgeRealtimeReceiveHistory.AppendAsync(db,Row());
 Check((await db.Queryable<EdgeRealtimeReceiveDailySummary>().FirstAsync()).ReceiveCount==2,"repeated message IDs count as separate receipts");
 await Task.WhenAll(Enumerable.Range(0,12).Select(async _=>{using var copy=db.CopyNew();await EdgeRealtimeReceiveHistory.AppendAsync(copy,Row());}));
 Check((await db.Queryable<EdgeRealtimeReceiveDailySummary>().FirstAsync()).ReceiveCount==14&&await db.Queryable<EdgeRealtimeReceiveRecord>().AS(EdgeRealtimeReceiveHistory.Table(today)).CountAsync()==14,"concurrent detail and totals remain consistent");
 var repeated=Row();await EdgeRealtimeReceiveHistory.AppendAsync(db,repeated);try{await EdgeRealtimeReceiveHistory.AppendAsync(db,repeated);}catch{}Check((await db.Queryable<EdgeRealtimeReceiveDailySummary>().FirstAsync()).ReceiveCount==15,"failed detail insert cannot increment summary");
 await EdgeRealtimeReceiveHistory.AppendAsync(db,Row("hidden"));
 Proxy.Access=new ApplicationAccessContext{UserId="viewer",AppCode="A",Permissions=new(){"EdgeGatewayConsole"},SourceKeys=new(){"tenant\u001fdevice"},DeviceCodes=new(){"device"}};
 var api=new calmadmin.Controllers.EdgeRealtimeHistoryController(scope,DispatchProxy.Create<ISystemApplicationService,Proxy>());
 JsonElement Data(IActionResult result)=>JsonSerializer.SerializeToElement(((JsonResult)result).Value,new JsonSerializerOptions{PropertyNamingPolicy=JsonNamingPolicy.CamelCase}).GetProperty("data");
 var summary=Data(await api.Summary(today.ToString("yyyy-MM-dd"),null,null,null));Check(summary.GetProperty("total").GetInt32()==1,"summary filters devices by data-source and device grants");
 var messages=Data(await api.Messages(today.ToString("yyyy-MM-dd"),"tenant","device",null));Check(messages.GetProperty("total").GetInt32()==15&&!messages.ToString().Contains("payloadJson"),"message list omits large JSON payloads");
 var detail=Data(await api.Messages(today.ToString("yyyy-MM-dd"),"tenant","device",null,id:repeated.Id));Check(detail.GetProperty("payloadJson").GetString()=="{\"actual\":1}","on-demand JSON preserves actual message");
 try{await api.Messages(today.ToString("yyyy-MM-dd"),"tenant","hidden",null);throw new Exception("privilege");}catch(UnauthorizedAccessException){Check(true,"unauthorized message detail denied");}
 try{await api.Summary(today.AddDays(-2).ToString("yyyy-MM-dd"),null,null,null);throw new Exception("expired query");}catch(ArgumentException){Check(true,"expired day rejected");}
 db.CodeFirst.InitTables<EdgeRealtimeDeviceSnapshotEntity>();await db.Insertable(new EdgeRealtimeDeviceSnapshotEntity{TenantMark="tenant",DeviceCode="old-device",ModelMark="inherited-model",SourceTimestamp=DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeMilliseconds(),DataTime=DateTime.Now.AddHours(1)}).ExecuteCommandAsync();
 var mapper=new AutoMapper.MapperConfiguration(c=>c.AddProfile<上传MES.Config.AutoMapperConfigs>()).CreateMapper();var receiver=new EdgeRealtimeDataService(scope,mapper,DispatchProxy.Create<IEdgeGatewayFeatureService,Proxy>(),DispatchProxy.Create<IEdgeDashboardTelemetryProcessor,Proxy>(),DispatchProxy.Create<IEdgeDashboardService,Proxy>(),Microsoft.Extensions.Logging.Abstractions.NullLogger<EdgeRealtimeDataService>.Instance);
 var result=await receiver.ReceiveAsync(new(){TenantMark="tenant",DeviceMark="old-device",Time=DateTimeOffset.UtcNow.AddHours(-1).ToUnixTimeMilliseconds(),DataList=[new(){Data=new(){["x"]=1}},new(){Data=new(){["y"]=2}}]},default);
 var oldSummary=await db.Queryable<EdgeRealtimeReceiveDailySummary>().FirstAsync(x=>x.DeviceMark=="old-device");Check(result.IgnoredOlderCount==1&&oldSummary.ReceiveCount==1&&oldSummary.ModelMark=="inherited-model","older batched report counted once and inherits device model");
 Check(await db.Queryable<EdgeRealtimeReceiveRecord>().AS(EdgeRealtimeReceiveHistory.Table(today)).AnyAsync(x=>x.DeviceMark=="old-device"&&x.ProcessingStatus=="OlderIgnored"),"old report remains inspectable");
 await EdgeRealtimeReceiveHistory.AppendAsync(db,Row(day:today.AddDays(-1)));await EdgeRealtimeReceiveHistory.AppendAsync(db,Row(day:today.AddDays(-2)));
 await db.Ado.ExecuteCommandAsync("CREATE TABLE EdgeRealtimeReceive_Archive(Id int)");await EdgeRealtimeReceiveHistory.CleanupAsync(db,DateTime.UtcNow);await EdgeRealtimeReceiveHistory.CleanupAsync(db,DateTime.UtcNow);
 Check(db.DbMaintenance.IsAnyTable(EdgeRealtimeReceiveHistory.Table(today),false)&&db.DbMaintenance.IsAnyTable(EdgeRealtimeReceiveHistory.Table(today.AddDays(-1)),false)&&!db.DbMaintenance.IsAnyTable(EdgeRealtimeReceiveHistory.Table(today.AddDays(-2)),false),"hard cleanup retains today/yesterday and drops expired table");
 Check(!await db.Queryable<EdgeRealtimeReceiveDailySummary>().AnyAsync(x=>x.StatDate<today.AddDays(-1))&&db.DbMaintenance.IsAnyTable("EdgeRealtimeReceive_Archive",false),"summary hard deleted and unrelated table protected");
 Check(await db.Queryable<EdgeRealtimeDeviceSnapshotEntity>().CountAsync()==1,"cleanup preserves latest device snapshot");
 Console.WriteLine("ALL REALTIME HISTORY CHECKS PASSED");
}finally{SqlConnection.ClearAllPools();await new SqlCommand($"ALTER DATABASE [{name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{name}]",master).ExecuteNonQueryAsync();}
static void Check(bool ok,string text){if(!ok)throw new Exception(text);Console.WriteLine("PASS "+text);}
public class Proxy:DispatchProxy{public static ApplicationAccessContext Access=new();protected override object? Invoke(MethodInfo? method,object?[]? args)=>method!.Name=="GetAccessAsync"?Task.FromResult(Access):method.ReturnType==typeof(Task)?Task.CompletedTask:throw new NotSupportedException(method.Name);}
