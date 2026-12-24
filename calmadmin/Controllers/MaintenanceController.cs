using Interface;
using Service;
using Model.Maintenance;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
namespace calmadmin.Controllers;
[ApiController, Authorize, Route("api/board-monitor")]
public sealed class BoardMonitorController(BoardMonitor monitor, ISystemApplicationService applications) : ControllerBase
{
    [HttpPost("heartbeat")]
    public async Task<IActionResult> Beat(BoardBeat beat)
    {
        var access = await applications.GetAccessAsync(User, true);
        return Ok(new { code = 200, data = new { command = monitor.Beat(access, beat) } });
    }
}

[ApiController,Authorize,Route("api/maintenance")]
public sealed class MaintenanceController(MaintenanceService service,ISystemApplicationService applications):ControllerBase
{
 private string Actor = "";
 private string AppCode = "";
 private async Task Admin(){var a=await applications.GetAccessAsync(User,true);if(!a.PlatformAdministrator||!a.AllResources||!a.HasPermission("Maintenance")||string.IsNullOrEmpty(a.UserId))throw new UnauthorizedAccessException("需要上位机运维管理员权限");Actor=a.UserId;AppCode=a.AppCode;}
 private static IActionResult OkData(object? data)=>new JsonResult(new {code=200,msg="success",data});
 [HttpGet("boards")]
 public async Task<IActionResult> Boards([FromServices] BoardMonitor monitor)
 {
     await Admin();
     return OkData(monitor.List(AppCode));
 }

 [HttpPost("boards/{id:guid}/refresh")]
 public async Task<IActionResult> RefreshBoard(Guid id, [FromServices] BoardMonitor monitor, [FromServices] ILogger<MaintenanceController> logger)
 {
     await Admin();
     var app = AppCode;
     monitor.Refresh(app,id);
     logger.LogInformation("Board refresh requested by {Actor} in {App} for {Id}", Actor, app, id);
     return OkData(true);
 }

 [HttpGet("overview")]
 public async Task<IActionResult> Overview()
 {
     await Admin();
     return OkData(await service.Overview());
 }

 [HttpGet("audits")]
 public async Task<IActionResult> AuditPage(long? taskId, string? operation, int page = 1)
 {
     await Admin();
     return OkData(await service.AuditPage(taskId, operation, page));
 }

 [HttpGet("terminals")] public async Task<IActionResult> Terminals(){await Admin();return OkData(await service.Terminals());}
 [HttpPost("terminals")] public async Task<IActionResult> CreateTerminal(TerminalInput input){await Admin();return OkData(await service.CreateTerminal(input));}
 [HttpGet("releases")] public async Task<IActionResult> Releases(){await Admin();return OkData(await service.Releases());}
 [HttpPost("releases"),RequestSizeLimit(537919488)] public async Task<IActionResult> Upload(IFormFile file,[FromForm]string version,[FromForm]string notes,CancellationToken ct){await Admin();if(!file.FileName.EndsWith(".zip",StringComparison.OrdinalIgnoreCase))throw new ArgumentException("请选择 ZIP 包");using var stream=file.OpenReadStream();return OkData(await service.Upload(stream,version,notes,ct));}
 [HttpGet("tasks")] public async Task<IActionResult> Tasks(){await Admin();return OkData(await service.Tasks());}
 [HttpPost("tasks")] public async Task<IActionResult> Task(TaskInput input){await Admin();return OkData(await service.CreateTask(input));}
 [HttpGet("tasks/{id:long}/deployment")] public async Task<IActionResult> Deployment(long id){await Admin();return OkData(await service.Deployment(id));}
 [HttpPost("tasks/{id:long}/deployment")] public async Task<IActionResult> Configure(long id,DeploymentInput input){await Admin();await service.ConfigureDeployment(id,input,Actor);return OkData(true);}
 [HttpPost("tasks/{id:long}/release-batch")] public async Task<IActionResult> ReleaseBatch(long id){await Admin();await service.ReleaseBatch(id,Actor);return OkData(true);}
 [HttpPost("tasks/{id:long}/submit")] public async Task<IActionResult> Submit(long id){await Admin();await service.Submit(id,Actor);return OkData(true);}
 [HttpPost("tasks/{id:long}/approve")] public async Task<IActionResult> Approve(long id,ReviewInput input){await Admin();await service.Review(id,Actor,true,input.Note);return OkData(true);}
 [HttpPost("tasks/{id:long}/reject")] public async Task<IActionResult> Reject(long id,ReviewInput input){await Admin();await service.Review(id,Actor,false,input.Note);return OkData(true);}
 [HttpGet("tasks/{id:long}/audits")] public async Task<IActionResult> Audits(long id){await Admin();return OkData(await service.Audits(id));}
 [HttpGet("tasks/{id:long}/occupations")] public async Task<IActionResult> Occupations(long id){await Admin();return OkData(await service.Occupations(id));}
 [HttpPost("tasks/{id:long}/reconcile")] public async Task<IActionResult> Reconcile(long id,ReconcileInput input){await Admin();await service.Reconcile(id,input,Actor);return OkData(true);}
 [HttpGet("tasks/{id:long}/targets")] public async Task<IActionResult> Targets(long id){await Admin();return OkData(await service.Targets(id));}
 [HttpPost("tasks/{id:long}/{state}")] public async Task<IActionResult> State(long id,string state){await Admin();await service.ChangeState(id,state,Actor);return OkData(true);}
}
[ApiController,AllowAnonymous,Route("api/v1/devices/{deviceId}")]
public sealed class MaintenanceDeviceController(MaintenanceService service):ControllerBase
{
 private Task<MaintenanceTerminal> Device(string id)=>service.Authenticate(id,Request.Headers.Authorization.ToString().Replace("Bearer ","",StringComparison.OrdinalIgnoreCase));
 [HttpPost("register")] public async Task<object> Register(string deviceId,RegisterInput input)=>await service.Register(deviceId,input);
 [HttpPost("heartbeat")] public async Task<object> Heartbeat(string deviceId,HeartbeatInput input){await service.Beat(await Device(deviceId),input);return new {serverTime=DateTime.UtcNow,assignmentRevision=1};}
 [HttpPost("updates/check")] public async Task<object> Check(string deviceId)=>await service.Check(await Device(deviceId));
 [HttpGet("updates/{taskId:long}/download")] public async Task<IActionResult> Download(string deviceId,long taskId){var file=await service.Download(await Device(deviceId),taskId);return PhysicalFile(file.Path,"application/zip",$"StaticSealDetect-{file.Version}.zip",true);}
 [HttpPost("updates/{taskId:long}/permit")] public async Task<object> Permit(string deviceId,long taskId,PermitInput input)=>await service.Permit(await Device(deviceId),taskId,input);
 [HttpPost("updates/results")] public async Task<object> Result(string deviceId,ResultInput input){await service.Result(await Device(deviceId),input);return new {accepted=true};}
}
