using System.Text;
using System.Text.Json;
using Interface;
using Model.Agent;
using Model.EmailPush;
using Model.WorkTasks;
using Model.SystemApplications;
using SqlSugar;
namespace Service;
public sealed class WorkMailBusyException():InvalidOperationException("摘要正在生成，请稍后重试");
public static class WorkTaskMailComposer
{
 public static async Task AuthorizeAsync(ISqlSugarClient db,WorkDelivery delivery,WorkMailContent mail)
 {
  using var fresh=db.CopyNew();db=fresh;
  if (!await RoleApplicationAccess.IsAdmittedAsync(db, delivery.RecipientId, delivery.AppCode))
      throw new UnauthorizedAccessException("邮件接收人或应用准入已停用");
  if(mail.AppCode!=delivery.AppCode||mail.RecipientId!=delivery.RecipientId)throw new UnauthorizedAccessException("邮件摘要身份不一致");
  var actor=new WorkActor(new ApplicationAccessContext{AppCode=delivery.AppCode,UserId=delivery.RecipientId});
  foreach(var id in JsonSerializer.Deserialize<string[]>(mail.TaskIdsJson)??[]){var task=await db.Queryable<WorkTask>().FirstAsync(x=>x.Id==id&&x.AppCode==delivery.AppCode);if(task==null||!await WorkTaskService.CanRead(db,actor,task))throw new UnauthorizedAccessException("邮件任务范围已变化");if(delivery.Perspective=="Employee"&&task.AssigneeId!=delivery.RecipientId&&!await db.Queryable<WorkTaskParticipant>().AnyAsync(x=>x.AppCode==delivery.AppCode&&x.TaskId==id&&x.UserId==delivery.RecipientId&&x.Enabled))throw new UnauthorizedAccessException("邮件协作关系已撤销");}
 }
 public static async Task<string> ComposeAsync(ISqlSugarClient db,WorkDelivery delivery,IAgentModelClient model)
 {
  var mail=await db.Queryable<WorkMailContent>().InSingleAsync(delivery.Id);
  if(mail==null)
  {
   var now=DateTime.UtcNow;var start=TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(TimeZoneInfo.ConvertTimeFromUtc(now,TimeZoneInfo.FindSystemTimeZoneById("China Standard Time")).Date,DateTimeKind.Unspecified),TimeZoneInfo.FindSystemTimeZoneById("China Standard Time"));
   var lastMail=await db.Queryable<WorkMailContent>().Where(x=>x.AppCode==delivery.AppCode&&x.RecipientId==delivery.RecipientId&&x.EmailTaskId!=null&&SqlFunc.Subqueryable<EmailPushDeliveryEntity>().Where(d=>d.TaskId==x.EmailTaskId&&d.Status=="Sent").Any()).OrderByDescending(x=>x.CutoffUtc).FirstAsync();
   var reportStart=lastMail!=null&&lastMail.CutoffUtc>start?lastMail.CutoffUtc:start;
   var memberships=await db.Queryable<WorkTaskParticipant>().Where(x=>x.AppCode==delivery.AppCode&&x.UserId==delivery.RecipientId&&x.Enabled).Select(x=>x.TaskId).ToListAsync();
   var all=await db.Queryable<WorkTask>().Where(x=>x.AppCode==delivery.AppCode&&x.Status!="Draft"&&(x.Status!="Completed"&&x.Status!="Cancelled"||x.UpdatedAtUtc>=start)).OrderByDescending(x=>x.UpdatedAtUtc).ToListAsync();
   var actor=new WorkActor(new ApplicationAccessContext{UserId=delivery.RecipientId,AppCode=delivery.AppCode});
   var tasks=new List<WorkTask>();foreach(var task in all){var personal=task.AssigneeId==delivery.RecipientId||memberships.Contains(task.Id);if((personal||delivery.Perspective=="Leader"&&await WorkTaskService.HasTeamMailAccess(db,actor,task))&&await WorkTaskService.CanRead(db,actor,task))tasks.Add(task);}
   tasks=tasks.DistinctBy(x=>x.Id).ToList();
   if(tasks.Count==0)throw new UnauthorizedAccessException("没有可汇总的本人或授权团队任务");
   var detailedTasks = tasks.Take(50).ToList();
   var assigneeIds = detailedTasks.Select(x => x.AssigneeId).Distinct().ToArray();
   var assignees = await db.Queryable<Model.User.SysUserInfo>()
       .Where(x => assigneeIds.Contains(x.UserId))
       .Select(x => new { x.UserId, x.NickName, x.UserName })
       .ToListAsync();
   var assigneeNames = assignees.ToDictionary(
       x => x.UserId,
       x => string.IsNullOrWhiteSpace(x.NickName) ? x.UserName : x.NickName,
       StringComparer.OrdinalIgnoreCase);
   var requirementsLimit = 30_000 / detailedTasks.Count;
   var source=new List<object>();var facts=new StringBuilder($"工作任务个人总结\n汇总截止（北京时间）：{now.AddHours(8):yyyy-MM-dd HH:mm}\n本人主责：{tasks.Count(x=>x.AssigneeId==delivery.RecipientId)}；本人协作：{tasks.Count(x=>x.AssigneeId!=delivery.RecipientId&&memberships.Contains(x.Id))}；团队其他任务：{tasks.Count(x=>x.AssigneeId!=delivery.RecipientId&&!memberships.Contains(x.Id))}\n任务共{tasks.Count}项；按最后变更展示前50项明细，完整清单请登录系统。\n");
   foreach(var task in detailedTasks)
   {
    var reports=await db.Queryable<WorkReport>().Where(x=>x.AppCode==delivery.AppCode&&x.TaskId==task.Id&&x.CreatedAtUtc>reportStart&&x.CreatedAtUtc<=now).OrderByDescending(x=>x.CreatedAtUtc).Take(10).ToListAsync();
    var milestones=task.PlanId==null?[]:await db.Queryable<WorkMilestone>().Where(x=>x.AppCode==delivery.AppCode&&x.TaskId==task.Id&&x.PlanId==task.PlanId).OrderBy(x=>x.Sort).ToListAsync();
    var reportIds=reports.Select(x=>x.Id).ToArray();
    var links=reportIds.Length==0?[]:await db.Queryable<WorkAttachmentLink>().Where(x=>x.AppCode==delivery.AppCode&&x.TaskId==task.Id&&x.Kind=="Report"&&reportIds.Contains(x.RecordId)).ToListAsync();
    var fileIds=links.Select(x=>x.AttachmentId).Distinct().ToArray();
    var files=fileIds.Length==0?[]:await db.Queryable<WorkAttachment>().Where(x=>x.AppCode==delivery.AppCode&&x.Status=="Ready"&&fileIds.Contains(x.Id)).Select(x=>new{x.Name,x.OwnerId,x.Size}).ToListAsync();
    var submissions=await db.Queryable<WorkSubmission>().Where(x=>x.AppCode==delivery.AppCode&&x.TaskId==task.Id&&x.SubmittedAtUtc!=null&&x.SubmittedAtUtc<=now).OrderByDescending(x=>x.SubmittedAtUtc).Take(3).Select(x=>new{x.ActorId,x.Status,x.Text,x.SubmittedAtUtc}).ToListAsync();
    var role=task.AssigneeId==delivery.RecipientId?"主责":memberships.Contains(task.Id)?"协作":"团队查看";
    var assigneeName = assigneeNames.GetValueOrDefault(task.AssigneeId);
    if (string.IsNullOrWhiteSpace(assigneeName)) assigneeName = "姓名未登记";
    var statusName = StatusName(task.Status);
    source.Add(new{task.Id,task.Title,Role=role,Status=statusName,task.Progress,task.Blocked,task.CommittedDueAtUtc,AssigneeName=assigneeName,task.Requirements,task.AcceptanceCriteria,PlannedMilestones=milestones.Select(x=>new{x.Title,x.DueAtUtc}),SharedReportFiles=files,FormalSubmissions=submissions,Reports=reports.Select(x=>new{x.Id,x.ActorId,IsRecipient=x.ActorId==delivery.RecipientId,x.Kind,Text=x.Text[..Math.Min(x.Text.Length,1500)],x.NextStep,x.Progress,x.Blocked}),DiscussionWindowStartUtc=reportStart,ReportsLimitedToLatest=10});
    var requirements = string.IsNullOrWhiteSpace(task.Requirements) ? "未填写" : task.Requirements;
    if (requirements.Length > requirementsLimit)
    {
        var end = char.IsHighSurrogate(requirements[requirementsLimit - 1]) ? requirementsLimit - 1 : requirementsLimit;
        requirements = requirements[..end] + "\n（正文较长，完整内容请在系统中查看）";
    }
    facts.AppendLine($"\n[{role}] 任务标题：{task.Title}");
    facts.AppendLine($"任务正文（任务要求）：\n{requirements}");
    facts.AppendLine($"任务状态：{statusName}；主责：{assigneeName}；任务整体进度：{task.Progress}%；阻塞：{(task.Blocked ? "是" : "否")}；承诺完成：{task.CommittedDueAtUtc?.AddHours(8).ToString("yyyy-MM-dd HH:mm") ?? "待确认"}");
    foreach(var m in milestones.Take(12))facts.AppendLine($"计划节点：{m.Title}，计划时间：{m.DueAtUtc.AddHours(8):yyyy-MM-dd HH:mm}（未据此推断完成）");
   }
   foreach(var group in tasks.GroupBy(x=>x.Status))facts.AppendLine($"状态统计：{StatusName(group.Key)} {group.Count()}项");
   facts.AppendLine($"阻塞任务：{tasks.Count(x=>x.Blocked)}项");
   var sourceJson=JsonSerializer.Serialize(new{RecipientId=delivery.RecipientId,Tasks=source,AllTaskCount=tasks.Count});
   if(sourceJson.Length>180000)throw new InvalidOperationException("任务资料过多，需缩小汇总范围后重试");
   mail=new(){Id=delivery.Id,AppCode=delivery.AppCode,RecipientId=delivery.RecipientId,AgentCode=AgentCodes.WorkTaskMail,CutoffUtc=now,TaskIdsJson=JsonSerializer.Serialize(tasks.Select(x=>x.Id)),SourceJson=sourceJson,Body=facts.ToString()};
   try{await db.Insertable(mail).ExecuteCommandAsync();}catch{mail=await db.Queryable<WorkMailContent>().InSingleAsync(delivery.Id)??throw new InvalidOperationException("邮件摘要快照保存失败");}
  }
  await AuthorizeAsync(db,delivery,mail);
  if(mail.Status=="Ready")return mail.Body;
  var owner=Guid.NewGuid().ToString("N");var until=DateTime.UtcNow.AddMinutes(3);var nowUtc=DateTime.UtcNow;
  if(await db.Updateable<WorkMailContent>().SetColumns(x=>new WorkMailContent{AgentCode=AgentCodes.WorkTaskMail,LeaseOwner=owner,LeaseUntilUtc=until,Status="Generating"}).Where(x=>x.Id==mail.Id&&x.Status!="Ready"&&(x.LeaseUntilUtc==null||x.LeaseUntilUtc<nowUtc)).ExecuteCommandAsync()!=1)throw new WorkMailBusyException();
  try
  {
   string? summary=null;
   for(var attempt=0;attempt<3;attempt++)
   {
    using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(30));
    try{var reply=await model.GenerateReplyAsync(new AgentModelRequest{AgentCode=AgentCodes.WorkTaskMail,UserId=AgentModelConfigurationScope.SystemOwnerUserId,SystemPrompt=WorkTaskMailAgentModuleProvider.SummaryPrompt,UserMessage=mail.SourceJson},timeout.Token);if(reply.Success&&!string.IsNullOrWhiteSpace(reply.Content)&&reply.Content.Length<=8000){summary=reply.Content;break;}}catch(Exception){/* finite retry; never expose provider response */}
   }
   if(summary==null)throw new InvalidOperationException("大模型汇总失败，邮件未发送，请检查模型后重试");
   var body=mail.Body+"\n大模型汇总（关键状态及期限以系统事实清单为准）：\n"+summary+"\n\n请在系统工作任务中查看完整详情；使用个人MCP页面复制本人连接地址。附件：工作任务MCP使用指南。";
   if(body.Length>100000)throw new InvalidOperationException("邮件摘要过长");
   await AuthorizeAsync(db,delivery,mail);
   if(await db.Updateable<WorkMailContent>().SetColumns(x=>new WorkMailContent{Body=body,Status="Ready",LeaseOwner=null,LeaseUntilUtc=null}).Where(x=>x.Id==mail.Id&&x.LeaseOwner==owner).ExecuteCommandAsync()!=1)throw new InvalidOperationException("摘要生成租约已变化");
   return body;
  }
  catch{await db.Updateable<WorkMailContent>().SetColumns(x=>new WorkMailContent{Status="Failed",LeaseOwner=null,LeaseUntilUtc=null}).Where(x=>x.Id==mail.Id&&x.LeaseOwner==owner).ExecuteCommandAsync();throw;}
 }

 private static string StatusName(string status) => status switch
 {
    "Draft" => "草稿",
    "PendingAssessment" => "待评估",
    "InProgress" => "执行中",
    "PendingReview" => "待验收",
    "Completed" => "已完成",
    "Cancelled" => "已取消",
    _ => status
 };
}
