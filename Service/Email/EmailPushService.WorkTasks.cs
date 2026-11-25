using Model.EmailPush;

namespace Service;

public sealed partial class EmailPushService
{
    public async Task<EmailEnqueueResult> EnqueueWorkTaskAsync(string deliveryId)
    {
        using var operation=DatabaseOperationScope.Begin(scope);
        var (row,body)=await WorkTaskChannelPolicy.ResolveAsync(Db,deliveryId,"Email");
        if (applications == null) throw new InvalidOperationException("工作任务消息授权服务不可用");
        await applications.GetChannelAccessAsync(row.RecipientId,row.AppCode);
        var subject = body.Split('\n')[0];
        if (subject is not ("工作任务下派提醒" or "工作任务主动提醒")) subject = "工作任务日终状态";
        if(workMailModel==null)throw new InvalidOperationException("邮件汇总模型服务不可用");
        body=await WorkTaskMailComposer.ComposeAsync(Db,row,workMailModel);
        var existing=await Db.Queryable<EmailPushTaskEntity>().FirstAsync(x=>x.CreatedBy==WorkTaskChannelPolicy.Prefix+deliveryId&&x.Source=="WorkTask");
        if(existing!=null){await Db.Updateable<EmailPushTaskEntity>().SetColumns(x=>new EmailPushTaskEntity{Body=body,GuideVersion=existing.GuideVersion??WorkTaskMailAttachments.CurrentVersion}).Where(x=>x.Id==existing.Id).ExecuteCommandAsync();await Db.Updateable<Model.WorkTasks.WorkMailContent>().SetColumns(x=>x.EmailTaskId==existing.Id).Where(x=>x.Id==deliveryId).ExecuteCommandAsync();return new EmailEnqueueResult{TaskId=existing.Id,Duplicate=true};}
        var result=await EnqueueCoreAsync(WorkTaskChannelPolicy.Prefix + deliveryId,row.AppCode,new EmailEnqueueDto
        { RecipientUserIds=[row.RecipientId], Subject=subject, Body=body, IdempotencyKey=deliveryId, Confirm=true },"WorkTask");
        await Db.Updateable<Model.WorkTasks.WorkMailContent>().SetColumns(x=>x.EmailTaskId==result.TaskId).Where(x=>x.Id==deliveryId).ExecuteCommandAsync();
        return result;
    }
}
