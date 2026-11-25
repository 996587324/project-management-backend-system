using System.Reflection;
using System.Text.Json;
using Interface;
using Microsoft.Data.SqlClient;
using Model.Agent;
using Model.EmailPush;
using Model.SystemApplications;
using Model.User;
using Model.WorkTasks;
using Service;
using SqlSugar;
using MimeKit;
var name="CodexMailSummary_"+Guid.NewGuid().ToString("N");var server=@"Server=(localdb)\MSSQLLocalDB;Integrated Security=true;Encrypt=false;Connect Timeout=15";
await using var master=new SqlConnection(new SqlConnectionStringBuilder(server){InitialCatalog="master"}.ConnectionString);await master.OpenAsync();await new SqlCommand($"CREATE DATABASE [{name}] COLLATE Chinese_PRC_CI_AS",master).ExecuteNonQueryAsync();
try{
 using var scope=new SqlSugarScope(new ConnectionConfig{ConfigId="calmadmin",DbType=SqlSugar.DbType.SqlServer,InitKeyType=InitKeyType.Attribute,IsAutoCloseConnection=true,ConnectionString=new SqlConnectionStringBuilder(server){InitialCatalog=name}.ConnectionString});
 await new SystemDatabaseInitializer(scope,LoggerFactory.Create(_=>{}).CreateLogger<SystemDatabaseInitializer>()).InitializeAsync(default);var db=scope.GetConnectionScope("calmadmin");var init=new WorkTaskInitializer(scope);await init.InitializeAsync(default);
 // Simulate the already deployed rule table lacking the new model configuration column.
 var defaults=await db.Ado.GetStringAsync("SELECT name FROM sys.default_constraints WHERE parent_object_id=OBJECT_ID('work_notification_rule') AND parent_column_id=COLUMNPROPERTY(OBJECT_ID('work_notification_rule'),'EmailAgentCode','ColumnId')");
 if(!string.IsNullOrEmpty(defaults))await db.Ado.ExecuteCommandAsync("ALTER TABLE work_notification_rule DROP CONSTRAINT ["+defaults.Replace("]","]]")+"]");
 await db.Ado.ExecuteCommandAsync("ALTER TABLE work_notification_rule DROP COLUMN EmailAgentCode");await new WorkTaskInitializer(scope).InitializeAsync(default);await new WorkTaskInitializer(scope).InitializeAsync(default);
 Check(db.DbMaintenance.GetColumnInfosByTableName("work_notification_rule",false).Any(x=>x.DbColumnName=="EmailAgentCode"&&!x.IsNullable),"old rule schema upgraded repeatedly");
 foreach(var id in new[]{"employee","other"}){await db.Insertable(new SysUserInfo{UserId=id,UserName=id,NickName=id=="employee"?"张三":"李四",Password="test",Enabled=true,Roles="R_USER",Email=id+"@example.test",CreateTime=DateTime.Now}).ExecuteCommandAsync();await db.Insertable(new SysUserApplicationEntity{UserId=id,AppCode="A",Enabled=true,PermissionsJson="[]",McpScopesJson="[]",UpdateTime=DateTime.Now}).ExecuteCommandAsync();}
 await db.Insertable(new WorkGrant{UserId="employee",Role="worker",Scope="Self"}).ExecuteCommandAsync();
 if(!await db.Queryable<WorkNotificationRule>().AnyAsync(x=>x.AppCode=="A"))await db.Insertable(new WorkNotificationRule{AppCode="A"}).ExecuteCommandAsync();
 await db.Updateable<WorkNotificationRule>().SetColumns(x=>new WorkNotificationRule{Enabled=true,Channels="Inbox,Email",EmailAgentCode="mail-summary"}).Where(x=>x.AppCode=="A").ExecuteCommandAsync();
 WorkTask T(string id,string owner)=>new(){Id=id,AppCode="A",GroupId="g",Title=id,AssigneeId=owner,Status="InProgress",RevisionId="rev",Progress=40,PlanId="plan"};
 var own=T("own-task","employee");
 own.Requirements="核对设备清单\n上传验收记录";
 await db.Insertable(new[]{own,T("collab-task","other"),T("hidden-task","other")}).ExecuteCommandAsync();
 foreach(var task in new[]{"own-task","collab-task"})await db.Insertable(new WorkTaskParticipant{AppCode="A",TaskId=task,UserId="employee"}).ExecuteCommandAsync();
 await db.Insertable(new WorkReport{AppCode="A",TaskId="collab-task",ActorId="employee",Kind="Comment",Text="本人的讨论内容"}).ExecuteCommandAsync();
 await db.Insertable(new WorkMilestone{AppCode="A",TaskId="own-task",PlanId="plan",Title="计划节点",DueAtUtc=DateTime.UtcNow.AddDays(1)}).ExecuteCommandAsync();
 var digest=new WorkDigest{AppCode="A",RecipientId="employee",Perspective="Employee",CutoffUtc=DateTime.UtcNow,BusinessDate="2026-11-04",SnapshotJson=JsonSerializer.Serialize(new[]{own},WorkTaskJson.Options)};await db.Insertable(digest).ExecuteCommandAsync();
 var delivery=new WorkDelivery{AppCode="A",OriginId=digest.Id,RecipientId="employee",Channel="Email",Perspective="Employee"};await db.Insertable(delivery).ExecuteCommandAsync();
 var emailInit=new EmailPushDatabaseInitializer(scope);await emailInit.InitializeAsync(default);await db.Updateable<EmailPushSettingEntity>().SetColumns(x=>x.Enabled==true).Where(x=>x.Id==1).ExecuteCommandAsync();
 var model=DispatchProxy.Create<IAgentModelClient,ModelProbe>();var mail=new EmailPushService(scope,emailInit,new Secrets(),new Transport(),DispatchProxy.Create<ISystemApplicationService,ApplicationProbe>(),model);
 var result=await mail.EnqueueWorkTaskAsync(delivery.Id);var content=await db.Queryable<WorkMailContent>().InSingleAsync(delivery.Id);
 Check(content.AgentCode==AgentCodes.WorkTaskMail,"dedicated work mail agent replaces legacy rule selection");
 using(var source=JsonDocument.Parse(content.SourceJson)){var tasks=source.RootElement.GetProperty("Tasks");Check(tasks.GetArrayLength()==2,"personal owner and collaborator tasks included once");Check(tasks.EnumerateArray().Any(x=>x.GetProperty("Role").GetString()=="协作"),"collaboration role explicit");}
 Check(!content.SourceJson.Contains("hidden-task")&&content.SourceJson.Contains("Comment")&&content.SourceJson.Contains("PlannedMilestones"),"authorized discussions and planned nodes supplied without unrelated tasks");
 var second=await mail.EnqueueWorkTaskAsync(delivery.Id);Check(result.TaskId==second.TaskId&&ModelProbe.Calls==1,"retries reuse summary and email job");
 var email=await db.Queryable<EmailPushTaskEntity>().InSingleAsync(result.TaskId);Check(email.GuideVersion=="v2"&&email.Body.Contains("本人主责：1；本人协作：1"),"factual counts and guide version persisted");
 Check(email.Body.Contains("任务标题：own-task"), "mail shows task title");
 Check(email.Body.ReplaceLineEndings("\n").Contains("任务正文（任务要求）：\n核对设备清单\n上传验收记录"), "mail shows original requirements");
 Check(email.Body.Contains("任务状态：执行中；主责：张三") && !email.Body.Contains("主责：employee"), "mail shows localized status and assignee name");
 using(var source=JsonDocument.Parse(content.SourceJson))
 {
     var ownSource=source.RootElement.GetProperty("Tasks").EnumerateArray().Single(x=>x.GetProperty("Id").GetString()==own.Id);
     Check(ownSource.GetProperty("AssigneeName").GetString()=="张三" && !ownSource.TryGetProperty("AssigneeId",out _),"model receives assignee name instead of account ID");
 }
 await mail.DispatchAsync(default);await mail.DispatchAsync(default);Check(Transport.Count==1&&ModelProbe.Calls==1,"send and repeat dispatch reuse generated model content");
 var mime=WorkTaskMailAttachments.CreateBody(email);Check(mime is Multipart&&((Multipart)mime).OfType<MimePart>().Any(x=>x.IsAttachment&&x.ContentType.MimeType=="application/pdf"),"work mail has actual PDF attachment");
 Check(WorkTaskMailAttachments.CreateBody(new(){Source="Manual",Body="test"}) is TextPart,"ordinary mail unchanged");
 await db.Updateable<WorkTaskParticipant>().SetColumns(x=>x.Enabled==false).Where(x=>x.TaskId=="collab-task"&&x.UserId=="employee").ExecuteCommandAsync();
 Check(!await WorkTaskChannelPolicy.AuthorizeAsync(db,"work:"+delivery.Id,"A","employee","Email"),"removed collaborator blocks previously expanded summary");
 await db.Updateable<WorkTaskParticipant>().SetColumns(x=>x.Enabled==true).Where(x=>x.TaskId=="collab-task"&&x.UserId=="employee").ExecuteCommandAsync();
 var secondDigest=new WorkDigest{AppCode="A",RecipientId="employee",Perspective="Employee",CutoffUtc=DateTime.UtcNow,BusinessDate="2026-11-05",SnapshotJson=digest.SnapshotJson};await db.Insertable(secondDigest).ExecuteCommandAsync();
 var failure=new WorkDelivery{AppCode="A",OriginId=secondDigest.Id,RecipientId="employee",Channel="Email",Perspective="Employee"};await db.Insertable(failure).ExecuteCommandAsync();ModelProbe.Fail=true;var before=ModelProbe.Calls;
 try{await mail.EnqueueWorkTaskAsync(failure.Id);throw new Exception("model failed but queued");}catch(InvalidOperationException){}
 Check(ModelProbe.Calls-before==3&&!await db.Queryable<EmailPushTaskEntity>().AnyAsync(x=>x.CreatedBy=="work:"+failure.Id),"model failure retries finitely and sends nothing");
 Check((await db.Queryable<WorkMailContent>().InSingleAsync(failure.Id)).Status=="Failed","failed summary remains visible in state");
 Console.WriteLine("ALL WORK MAIL CHECKS PASSED");
}finally{SqlConnection.ClearAllPools();await new SqlCommand($"ALTER DATABASE [{name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{name}]",master).ExecuteNonQueryAsync();}
static void Check(bool ok,string message){if(!ok)throw new Exception(message);Console.WriteLine("PASS "+message);}
public class ModelProbe:DispatchProxy{public static int Calls;public static bool Fail;protected override object? Invoke(MethodInfo? m,object?[]? args){Calls++;var request=(AgentModelRequest)args![0]!;if(request.AgentCode!=AgentCodes.WorkTaskMail)throw new Exception("wrong agent");return Task.FromResult(new AgentModelReply{Success=!Fail,Content=Fail?"":"总体进展：按任务记录执行。讨论中存在待确认事项。"});}}
public class ApplicationProbe:DispatchProxy{protected override object? Invoke(MethodInfo? m,object?[]? args)=>Task.FromResult(new ApplicationAccessContext{UserId=(string)args![0]!,AppCode=(string)args[1]!});}
public class Secrets:IEmailSecretProtector{public string Protect(string value)=>value;public string Unprotect(string value)=>value;}
public class Transport:IEmailTransport{public static int Count;public Task TestAsync(EmailPushSettingEntity s,CancellationToken c)=>Task.CompletedTask;public Task<EmailTransportResult> SendAsync(EmailPushSettingEntity s,EmailPushTaskEntity t,EmailPushDeliveryEntity d,CancellationToken c){Count++;return Task.FromResult(new EmailTransportResult{Status="Sent"});}}
