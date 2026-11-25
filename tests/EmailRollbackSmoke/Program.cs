using Microsoft.Data.SqlClient;
using Model.EmailPush;
using Service;
using SqlSugar;
var name="CodexEmailRollback_"+Guid.NewGuid().ToString("N");
var server=@"Server=(localdb)\MSSQLLocalDB;Integrated Security=true;Encrypt=false;Connect Timeout=15";
await using var master=new SqlConnection(new SqlConnectionStringBuilder(server){InitialCatalog="master"}.ConnectionString);
await master.OpenAsync();await new SqlCommand($"CREATE DATABASE [{name}]",master).ExecuteNonQueryAsync();
try {
 using var db=new SqlSugarClient(new ConnectionConfig{DbType=SqlSugar.DbType.SqlServer,InitKeyType=InitKeyType.Attribute,IsAutoCloseConnection=true,ConnectionString=new SqlConnectionStringBuilder(server){InitialCatalog=name}.ConnectionString});
 EmailPushSchema.Initialize(db);Check(db.Queryable<EmailPushSettingEntity>().Count()==1,"new SMTP database initializes");
 db.Updateable<EmailPushSettingEntity>().SetColumns(x=>new EmailPushSettingEntity{Host="smtp.example.test",ProtectedPassword="existing-protected-value"}).Where(x=>x.Id==1).ExecuteCommand();
 var taskId=db.Insertable(new EmailPushTaskEntity{RequestKey="retained",PayloadHash="retained",Subject="历史邮件",Body="历史正文"}).ExecuteReturnBigIdentity();
 db.Insertable(new EmailPushDeliveryEntity{TaskId=taskId,Address="test@example.test",Status="Sent"}).ExecuteCommand();
 db.Ado.ExecuteCommand("ALTER TABLE EmailPushSetting ADD Channel nvarchar(24) NOT NULL CONSTRAINT DF_EmailPushSetting_Channel DEFAULT N'Smtp' WITH VALUES, Region nvarchar(32) NOT NULL CONSTRAINT Custom_Region_Default DEFAULT N'cn-hangzhou' WITH VALUES");
 db.Ado.ExecuteCommand("ALTER TABLE EmailPushDelivery ADD Channel nvarchar(24) NULL, ProviderMessageId nvarchar(256) NULL, ProviderRequestId nvarchar(128) NULL");
 EmailPushSchema.Initialize(db);EmailPushSchema.Initialize(db);
 var setting=db.Queryable<EmailPushSettingEntity>().InSingle(1);
 Check(setting.Host=="smtp.example.test"&&setting.ProtectedPassword=="existing-protected-value","SMTP account preserved");
 Check(db.Queryable<EmailPushTaskEntity>().InSingle(taskId).Subject=="历史邮件","mail task and Unicode content preserved");
 Check(db.Queryable<EmailPushDeliveryEntity>().First().Status=="Sent","delivery history preserved");
 Check(!db.DbMaintenance.GetColumnInfosByTableName("EmailPushSetting",false).Any(x=>x.DbColumnName is "Channel" or "Region"),"retired columns removed without constraint error");
 db.Insertable(new EmailPushDeliveryEntity{TaskId=taskId,Address="new@example.test"}).ExecuteCommand();
 Check(db.Queryable<EmailPushDeliveryEntity>().Count()==2,"new SMTP delivery inserts after repeat initialization");
 Console.WriteLine("ALL ROLLBACK CHECKS PASSED");
}finally{SqlConnection.ClearAllPools();await new SqlCommand($"ALTER DATABASE [{name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{name}]",master).ExecuteNonQueryAsync();}
static void Check(bool ok,string message){if(!ok)throw new Exception(message);Console.WriteLine("PASS "+message);}
