using Interface;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Model.EdgeGateway;
using Service;
using SqlSugar;
namespace calmadmin.Controllers;

[ApiController, Authorize, Route("api/EdgeGateway/realtime-history")]
public sealed class EdgeRealtimeHistoryController(SqlSugarScope scope, ISystemApplicationService applications) : ControllerBase
{
    private async Task<Model.SystemApplications.ApplicationAccessContext> Access() { var a = await applications.GetAccessAsync(User, true); if (!a.HasPermission("EdgeGatewayConsole")) throw new UnauthorizedAccessException("没有实时接收查看权限"); return a; }
    private static DateTime Check(string? date) { var today = EdgeRealtimeReceiveHistory.Day(DateTime.UtcNow); if (date == null) return today; if (!DateTime.TryParseExact(date, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var day) || day < today.AddDays(-1) || day > today) throw new ArgumentException("仅可查看今天和昨天；更早记录已过期清理"); return day; }
    [HttpGet]
    public async Task<IActionResult> Summary(string? date, string? tenantMark, string? deviceMark, string? modelMark, int page = 1)
    {
        var access = await Access(); var day = Check(date); using var db = scope.GetConnection("calmadmin").CopyNew(); await EdgeRealtimeReceiveHistory.EnsureAsync(db, day);
        var sources = access.SourceKeys.ToArray(); var devices = access.DeviceCodes.ToArray();
        var query = db.Queryable<EdgeRealtimeReceiveDailySummary>().Where(x => x.StatDate == day)
         .WhereIF(!access.AllResources, x => sources.Contains(x.TenantMark + "\u001f" + x.DeviceMark) && devices.Contains(x.DeviceMark))
         .WhereIF(!string.IsNullOrWhiteSpace(tenantMark), x => x.TenantMark == tenantMark)
         .WhereIF(!string.IsNullOrWhiteSpace(deviceMark), x => x.DeviceMark.Contains(deviceMark!))
         .WhereIF(!string.IsNullOrWhiteSpace(modelMark), x => x.ModelMark == modelMark);
        RefAsync<int> total = 0; var rows = await query.OrderByDescending(x => x.LastReceivedAtUtc).OrderBy(x => x.Id).ToPageListAsync(Math.Max(1, page), 30, total);
        return new JsonResult(new { code = 200, msg = "success", data = new { records = rows, total = total.Value, today = EdgeRealtimeReceiveHistory.Day(DateTime.UtcNow).ToString("yyyy-MM-dd"), date = day.ToString("yyyy-MM-dd") } });
    }
    [HttpGet("messages")]
    public async Task<IActionResult> Messages(string date, string tenantMark, string deviceMark, string? modelMark, int page = 1, string? id = null)
    {
        var access = await Access(); var day = Check(date);
        if (!access.AllResources && (!access.SourceKeys.Contains(tenantMark + "\u001f" + deviceMark) || !access.DeviceCodes.Contains(deviceMark))) throw new UnauthorizedAccessException("没有该设备及数据源的查看权限");
        using var db = scope.GetConnection("calmadmin").CopyNew(); if (!db.DbMaintenance.IsAnyTable(EdgeRealtimeReceiveHistory.Table(day), false)) return new JsonResult(new { code = 200, data = new { records = Array.Empty<object>(), total = 0 } });
        var filterModel = modelMark != null || HttpContext?.Request.Query.ContainsKey("modelMark") == true;
        var selectedModel = modelMark ?? "";
        var query = db.Queryable<EdgeRealtimeReceiveRecord>().AS(EdgeRealtimeReceiveHistory.Table(day)).Where(x => x.TenantMark == tenantMark && x.DeviceMark == deviceMark).WhereIF(filterModel, x => x.ModelMark == selectedModel).WhereIF(id != null, x => x.Id == id);
        if (id != null) { var row = await query.FirstAsync(); if (row == null) return NotFound(new { code = 404, msg = "消息不存在或已清理" }); return new JsonResult(new { code = 200, data = row }); }
        RefAsync<int> total = 0; var rows = await query.OrderByDescending(x => x.ReceivedAtUtc).OrderBy(x => x.Id).Select(x => new { x.Id, x.TenantMark, x.DeviceMark, x.ModelMark, x.MessageId, x.SourceTimestamp, x.ReceivedAtUtc, x.PayloadBytes, x.ProcessingStatus }).ToPageListAsync(Math.Max(1, page), 30, total);
        return new JsonResult(new { code = 200, data = new { records = rows, total = total.Value } });
    }
}
