using Model.EdgeGateway;
using NPOI.SS.UserModel;
using NPOI.XSSF.Streaming;
using NPOI.XSSF.UserModel;

namespace Service;

public sealed partial class TclIotService
{
    private static readonly string[] ConnectionHeaders = ["连接编号", "连接名称", "平台地址", "启用", "自动更新令牌", "更新间隔（分钟）"];
    private static readonly string[] DeviceHeaders = ["连接编号", "连接名称", "设备名称", "租户标识", "模型标识", "设备标识", "平台设备 ID",
            "采集间隔（秒）", "定时采集", "参数总数", "已选参数数"];
    private static readonly string[] ParameterHeaders = ["连接编号", "租户标识", "模型标识", "设备标识", "平台设备 ID", "参数标识", "显示名称", "值类型", "启用"];
    public async Task<Stream> ExportConfigurationAsync(CancellationToken cancellationToken)
    {
        using var db = Db;
        // 只查询导出白名单，凭据、租约、错误信息和实时数据不进入工作簿。
        var connections = await db.Queryable<TclIotConnection>().OrderBy(x => x.Id)
            .Select(x => new { x.Id, x.Name, x.Enabled, x.AutoRenew, x.RefreshIntervalMinutes }).ToListAsync();
        var devices = await db.Queryable<TclIotDevice>().OrderBy(x => x.ConnectionId).OrderBy(x => x.Id)
            .Select(x => new TclIotDevice
            {
                ConnectionId = x.ConnectionId, Name = x.Name, TenantMark = x.TenantMark,
                ModelMark = x.ModelMark, DeviceMark = x.DeviceMark, PlatformDeviceId = x.PlatformDeviceId,
                PollIntervalSeconds = x.PollIntervalSeconds, Enabled = x.Enabled, ParametersJson = x.ParametersJson
            }).ToListAsync();
        var names = connections.ToDictionary(x => x.Id, x => x.Name);
        var template = new XSSFWorkbook();
        using var book = new SXSSFWorkbook(template, 100, true);
        var heading = book.CreateCellStyle();
        var font = book.CreateFont();
        font.IsBold = true;
        font.Color = IndexedColors.White.Index;
        heading.SetFont(font);
        heading.FillForegroundColor = IndexedColors.DarkTeal.Index;
        heading.FillPattern = FillPattern.SolidForeground;

        ISheet Sheet(string title, string[] labels, int[] widths)
        {
            var sheet = book.CreateSheet(title);
            sheet.CreateFreezePane(0, 1);
            var header = sheet.CreateRow(0);
            for (var i = 0; i < labels.Length; i++)
            {
                var cell = header.CreateCell(i, CellType.String);
                cell.SetCellValue(labels[i]);
                cell.CellStyle = heading;
                sheet.SetColumnWidth(i, widths[i] * 256);
            }
            return sheet;
        }
        static void Row(ISheet sheet, int index, params string[] values)
        {
            var row = sheet.CreateRow(index);
            for (var i = 0; i < values.Length; i++)
                row.CreateCell(i, CellType.String).SetCellValue(values[i]);
        }
        static string Flag(bool value) => value ? "是" : "否";
        var links = Sheet("平台连接", ConnectionHeaders,
            [14, 32, 32, 10, 18, 22]);
        var deviceSheet = Sheet("采集设备", DeviceHeaders, [14, 30, 38, 16, 24, 32, 26, 18, 14, 14, 16]);
        ISheet FieldSheet(int n) => Sheet(n == 1 ? "采集参数" : $"采集参数-{n}",
            ParameterHeaders,
            [14, 16, 24, 32, 26, 42, 40, 16, 10]);
        var fieldSheet = FieldSheet(1);
        int linkRow = 1, deviceRow = 1, fieldRow = 1, page = 1;
        foreach (var c in connections)
            Row(links, linkRow++, c.Id.ToString(), c.Name, TclIotClient.Origin, Flag(c.Enabled),
                Flag(c.AutoRenew == true), (c.RefreshIntervalMinutes ?? 90).ToString());
        foreach (var d in devices)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var fields = Parameters(d);
            Row(deviceSheet, deviceRow++, d.ConnectionId.ToString(), names[d.ConnectionId], d.Name, d.TenantMark,
                d.ModelMark, d.DeviceMark, d.PlatformDeviceId, d.PollIntervalSeconds.ToString(), Flag(d.Enabled),
                fields.Count.ToString(), fields.Count(p => p.Enabled).ToString());
            foreach (var p in fields)
            {
                if (fieldRow >= 1_048_576)
                {
                    fieldSheet = FieldSheet(++page);
                    fieldRow = 1;
                }
                Row(fieldSheet, fieldRow++, d.ConnectionId.ToString(), d.TenantMark, d.ModelMark,
                    d.DeviceMark, d.PlatformDeviceId, p.ParamMark, p.DisplayName, p.ValueType,
                    p.Missing ? "失效-" + Flag(p.Enabled) : Flag(p.Enabled));
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        // 流式写入时模板默认范围为 A1，依赖 dimension 的读取器会只显示第一个单元格。
        for (var i = 0; i < book.NumberOfSheets; i++)
        {
            var sheet = book.GetSheetAt(i);
            var xml = ((XSSFSheet)template.GetSheetAt(i)).GetCTWorksheet();
            var lastColumn = i switch { 0 => "F", 1 => "K", _ => "I" };
            xml.dimension = new() { @ref = $"A1:{lastColumn}{sheet.LastRowNum + 1}" };
        }
        var content = new MemoryStream();
        book.Write(content, true);
        content.Position = 0;
        return content;
    }
}
