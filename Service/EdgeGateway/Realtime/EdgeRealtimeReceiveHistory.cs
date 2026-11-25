using System.Globalization;
using Model.EdgeGateway;
using SqlSugar;
namespace Service;
public static class EdgeRealtimeReceiveHistory
{
 private static readonly SemaphoreSlim Gate=new(1,1);
 private static readonly HashSet<string> Ready=new();
 public static DateTime Day(DateTime utc)=>TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc,DateTimeKind.Utc),TimeZoneInfo.FindSystemTimeZoneById("China Standard Time")).Date;
 public static string Table(DateTime day)=>"EdgeRealtimeReceive_"+day.ToString("yyyyMMdd",CultureInfo.InvariantCulture);
 public static async Task EnsureAsync(ISqlSugarClient db,DateTime day)
 {
  var table=Table(day);var key=db.CurrentConnectionConfig.ConnectionString+table;
  await Gate.WaitAsync();try{if(Ready.Contains(key))return;
   db.CodeFirst.InitTables<EdgeRealtimeReceiveDailySummary>();
   await db.Ado.ExecuteCommandAsync($@"IF OBJECT_ID(N'dbo.{table}',N'U') IS NULL BEGIN
CREATE TABLE dbo.[{table}] (Id nvarchar(32) NOT NULL PRIMARY KEY,TenantMark nvarchar(64) NOT NULL,DeviceMark nvarchar(128) NOT NULL,ModelMark nvarchar(64) NOT NULL,MessageId nvarchar(128) NULL,SourceTimestamp bigint NULL,ReceivedAtUtc datetime2 NOT NULL,PayloadBytes int NOT NULL,PayloadJson nvarchar(max) NOT NULL,ProcessingStatus nvarchar(24) NOT NULL);
CREATE INDEX IX_{table}_DeviceTime ON dbo.[{table}](TenantMark,DeviceMark,ReceivedAtUtc DESC,Id);
END");Ready.Add(key);
  }finally{Gate.Release();}
 }
 public static async Task AppendAsync(ISqlSugarClient db,EdgeRealtimeReceiveRecord row)
 {
  var day=Day(row.ReceivedAtUtc);await EnsureAsync(db,day);
  var tx=await db.Ado.UseTranAsync(async()=>{
   await db.Insertable(row).AS(Table(day)).ExecuteCommandAsync();
   await db.Ado.ExecuteCommandAsync(@"UPDATE EdgeRealtimeReceiveDailySummary WITH (UPDLOCK,SERIALIZABLE) SET ReceiveCount=ReceiveCount+1,TotalPayloadBytes=TotalPayloadBytes+@bytes,LastReceivedAtUtc=CASE WHEN LastReceivedAtUtc<@received THEN @received ELSE LastReceivedAtUtc END,FirstReceivedAtUtc=CASE WHEN FirstReceivedAtUtc>@received THEN @received ELSE FirstReceivedAtUtc END WHERE StatDate=@day AND TenantMark=@tenant AND DeviceMark=@device AND ModelMark=@model;
IF @@ROWCOUNT=0 INSERT INTO EdgeRealtimeReceiveDailySummary(StatDate,TenantMark,DeviceMark,ModelMark,ReceiveCount,TotalPayloadBytes,FirstReceivedAtUtc,LastReceivedAtUtc) VALUES(@day,@tenant,@device,@model,1,@bytes,@received,@received);",new{day,tenant=row.TenantMark,device=row.DeviceMark,model=row.ModelMark,bytes=row.PayloadBytes,received=row.ReceivedAtUtc});
  });if(!tx.IsSuccess)throw tx.ErrorException!;
 }
 public static async Task StatusAsync(ISqlSugarClient db,DateTime utc,string id,string status)
 {
  if(!db.DbMaintenance.IsAnyTable(Table(Day(utc)),false))return;
  await db.Updateable<EdgeRealtimeReceiveRecord>().AS(Table(Day(utc))).SetColumns(x=>x.ProcessingStatus==status).Where(x=>x.Id==id).ExecuteCommandAsync();
 }
 public static async Task CleanupAsync(ISqlSugarClient db,DateTime utc)
 {
  await EnsureAsync(db,Day(utc));var cutoff=Day(utc).AddDays(-1);
  foreach(var table in db.DbMaintenance.GetTableInfoList(false))
   if(table.Name.StartsWith("EdgeRealtimeReceive_",StringComparison.Ordinal)&&DateTime.TryParseExact(table.Name[20..],"yyyyMMdd",CultureInfo.InvariantCulture,DateTimeStyles.None,out var day)&&day<cutoff)
    await db.Ado.ExecuteCommandAsync($"DROP TABLE dbo.[{Table(day)}]");
  await db.Deleteable<EdgeRealtimeReceiveDailySummary>().Where(x=>x.StatDate<cutoff).ExecuteCommandAsync();
 }
}
