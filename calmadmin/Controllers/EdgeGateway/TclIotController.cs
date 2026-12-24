using Interface;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Model.EdgeGateway;
using Service;

namespace calmadmin.Controllers;

[ApiController]
[Authorize]
[Route("api/EdgeGateway/tcl-iot")]
public sealed class TclIotController(TclIotService service, ISystemApplicationService applications,
    IEdgeGatewayFeatureService feature) : ControllerBase
{
    private async Task RequireAdminAsync(bool collecting = false)
    {
        var access = await applications.GetAccessAsync(User, true);
        if (!access.PlatformAdministrator || !access.HasPermission("EdgeGatewayConsole") || !access.AllResources)
            throw new UnauthorizedAccessException("平台采集连接与凭证仅限有边缘计算权限的平台管理员管理");
        if (collecting) await feature.EnsureEnabledAsync();
    }
    private static IActionResult Success(object? data) => new JsonResult(new { code = 200, msg = "success", data });

    [HttpGet("sources")]
    public async Task<IActionResult> Sources([FromServices] EdgeSourceRouter router)
    {
        await RequireAdminAsync();
        return Success(await router.OverviewAsync());
    }

    [HttpGet("sources/audit")]
    public async Task<IActionResult> SourceAudit([FromServices] EdgeSourceRouter router,string tenant,string device)
    {
        await RequireAdminAsync();
        return Success(await router.AuditAsync(tenant,device));
    }

    [HttpPost("sources")]
    public async Task<IActionResult> SaveSources([FromServices] EdgeSourceRouter router,[FromBody] SourceChoice[] choices)
    {
        await RequireAdminAsync();
        await router.SaveAsync(choices,(await applications.GetAccessAsync(User,true)).UserId);
        return Success(true);
    }

    [HttpGet("configuration-export")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> ExportConfiguration(CancellationToken cancellationToken)
    {
        await RequireAdminAsync();
        return File(await service.ExportConfigurationAsync(cancellationToken),
            "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            $"TCL-IoT-配置-{DateTime.Now:yyyyMMddHHmmss}.xlsx");
    }

    [HttpPost("configuration-import")]
    [RequestSizeLimit(12 * 1024 * 1024)]
    public async Task<IActionResult> ImportConfiguration(IFormFile file, [FromQuery] string? confirmation, CancellationToken cancellationToken)
    {
        await RequireAdminAsync();
        if (file.Length is 0 or > 10485760 || !file.FileName.EndsWith(".xlsx", StringComparison.OrdinalIgnoreCase))
            return BadRequest(new { code = 400, msg = "请选择不超过 10 MB 的 .xlsx 配置文件" });
        using var stream = file.OpenReadStream();
        try { return Success(await service.ImportConfigurationAsync(stream, confirmation, cancellationToken)); }
        catch (ArgumentException e) { return BadRequest(new { code = 400, msg = e.Message }); }
    }

    [HttpGet("connections")]
    public async Task<IActionResult> Connections() { await RequireAdminAsync(); return Success(await service.ConnectionsAsync()); }
    [HttpPost("connections")]
    public async Task<IActionResult> SaveConnection(TclIotConnectionSave input) { await RequireAdminAsync(); return Success(await service.SaveConnectionAsync(input)); }
    [HttpPost("connections/{id:int}/refresh")]
    public async Task<IActionResult> RefreshConnection(int id, CancellationToken cancellationToken)
    {
        await RequireAdminAsync(true);
        await service.RequestRefreshAsync(id);
        return Success(true);
    }
    [HttpGet("devices")]
    public async Task<IActionResult> Devices(int page = 1, string? keyword = null) { await RequireAdminAsync(); return Success(await service.DevicesAsync(page, keyword)); }
    [HttpPost("devices")]
    public async Task<IActionResult> SaveDevice(TclIotDeviceSave input) { await RequireAdminAsync(); return Success(await service.SaveDeviceAsync(input)); }
    [HttpGet("devices/{id:int}/parameters")]
    public async Task<IActionResult> Parameters(int id) { await RequireAdminAsync(); var row = await service.DeviceAsync(id); return Success(new { row.Version, Parameters = TclIotService.Parameters(row) }); }
    [HttpPost("devices/sync-batch")]
    public async Task<IActionResult> SyncBatch([FromBody] int[] ids)
    {
        await RequireAdminAsync(true);
        return Success(await service.QueueCatalogAsync(ids));
    }
    [HttpGet("devices/{id:int}/catalog-changes")]
    public async Task<IActionResult> CatalogChanges(int id)
    {
        await RequireAdminAsync();
        return Success(await service.CatalogChangesAsync(id));
    }
    [HttpPost("devices/{id:int}/sync")]
    public async Task<IActionResult> Sync(int id, CancellationToken cancellationToken) { await RequireAdminAsync(true); return Success(await service.SyncParametersAsync(id, cancellationToken)); }
    [HttpPost("devices/{id:int}/parameters")]
    public async Task<IActionResult> SaveParameters(int id, TclIotParameterSave input) { await RequireAdminAsync(); await service.SaveParametersAsync(id, input); return Success(true); }
    [HttpPost("devices/{id:int}/poll")]
    public async Task<IActionResult> Poll(int id, CancellationToken cancellationToken) { await RequireAdminAsync(true); await service.PollAsync(id, true, cancellationToken); return Success(true); }
    [HttpGet("devices/{id:int}/recent")]
    public async Task<IActionResult> Recent(int id) { await RequireAdminAsync(); return Success(await service.RecentAsync(id)); }
}
