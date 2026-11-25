using MimeKit;
using Model.EmailPush;
namespace Service;
public static class WorkTaskMailAttachments
{
 public const string CurrentVersion="v2";
 public static MimeEntity CreateBody(EmailPushTaskEntity task)
 {
  if(task.Source!="WorkTask")return new TextPart("plain"){Text=task.Body};
  var version=task.GuideVersion??"v1";
  if(version is not ("v1" or "v2"))throw new InvalidOperationException("邮件MCP指南版本不可用，停止发送");
  using var stream=typeof(WorkTaskMailAttachments).Assembly.GetManifestResourceStream($"WorkTaskMcpGuide.{version}.pdf")??throw new InvalidOperationException("邮件MCP指南缺失，停止发送");
  using var bytes=new MemoryStream();stream.CopyTo(bytes);
  var body=new BodyBuilder{TextBody=task.Body};body.Attachments.Add(version=="v2" ? "WorkBuddy工作任务MCP使用指南-v2.pdf" : "工作任务MCP使用指南-v1.pdf",bytes.ToArray(),new ContentType("application","pdf"));return body.ToMessageBody();
 }
}
