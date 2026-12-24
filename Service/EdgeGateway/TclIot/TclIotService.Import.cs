using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Model.EdgeGateway;
using NPOI.SS.UserModel;
using NPOI.XSSF.UserModel;

namespace Service;

public sealed partial class TclIotService
{
    public sealed record ImportResult(string Confirmation, string[] NewConnections, int Added, int Skipped,
        int Parameters, int Scheduled, string[] ReusedConnections);

    private sealed class ImportDevice(TclIotDevice device, int total, int selected, int row)
    {
        public TclIotDevice Device => device;
        public List<TclIotParameter> Fields { get; } = [];
        public int Row => row;
        public void Validate()
        {
            if (Fields.Count != total || Fields.Count(x => x.Enabled) != selected)
                throw new ArgumentException("参数总数或已选参数数与参数表不符");
            if (Fields.Count > 0) ValidateParameters(Fields);
            if (device.Enabled && selected == 0) throw new ArgumentException("定时采集至少需要一个启用参数");
            device.ParametersJson = JsonSerializer.Serialize(Fields);
        }
    }

    public async Task<ImportResult> ImportConfigurationAsync(Stream stream, string? confirmation, CancellationToken token)
    {
        using var bytes = new MemoryStream();
        await stream.CopyToAsync(bytes, token);
        var digest = SHA256.HashData(bytes.ToArray());
        var links = new Dictionary<int, TclIotConnection>();
        var devices = new Dictionary<string, ImportDevice>(StringComparer.OrdinalIgnoreCase);
        static string Key(string tenant, string mark) => tenant + "\u001f" + mark;
        string location = "工作簿";
        try
        {
            bytes.Position = 0;
            using (var zip = new ZipArchive(bytes, ZipArchiveMode.Read, true))
                if (zip.Entries.Count > 512 || zip.Entries.Sum(e => e.Length) > 96L * 1024 * 1024)
                    throw new ArgumentException("解压后文件过大，请分批导入");
            bytes.Position = 0;
            using var book = new XSSFWorkbook(bytes);
            IEnumerable<IRow> Rows(string title, string[] headers)
            {
                location = title;
                var sheet = book.GetSheet(title) ?? throw new ArgumentException("缺少工作表");
                if (!headers.SequenceEqual(headers.Select((_, i) => sheet.GetRow(0)?.GetCell(i)?.ToString()?.Trim())))
                    throw new ArgumentException("表头不匹配，请使用系统导出的模板");
                foreach (IRow row in sheet)
                {
                    token.ThrowIfCancellationRequested();
                    location = $"{title} 第 {row.RowNum + 1} 行";
                    if (row.RowNum == 0 || row.Cells.All(c => c.CellType == CellType.Blank)) continue;
                    if (row.Cells.Any(c => c.CellType is CellType.Formula or CellType.Error))
                        throw new ArgumentException("不支持公式或错误单元格");
                    yield return row;
                }
            }
            static string Text(IRow r, int i) => r.GetCell(i)?.ToString()?.Trim() ?? "";
            static int Number(IRow r, int i, int min, int max) =>
                int.TryParse(Text(r, i), out var n) && n >= min && n <= max ? n :
                    throw new ArgumentException($"第 {i+1} 列应为 {min} 到 {max} 的整数");
            static bool Flag(IRow r, int i) => Text(r, i) switch
            {
                "是" => true, "否" => false, _ => throw new ArgumentException($"第 {i+1} 列应填写是或否")
            };
            static string PlatformId(IRow r, int i) => r.GetCell(i)?.CellType == CellType.String
                ? Required(Text(r,i),64,"平台设备 ID") : throw new ArgumentException("平台设备 ID 必须为文本，避免精度丢失");

            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in Rows("平台连接", ConnectionHeaders))
            {
                var name = Required(Text(r,1),128,"连接名称");
                if (Text(r,2) != TclIotClient.Origin) throw new ArgumentException("平台地址不匹配");
                var link = new TclIotConnection { Name = name, RefreshIntervalMinutes = Number(r,5,15,120),
                    Enabled = false, AutoRenew = false, RefreshStatus = "Disabled" };
                if (!names.Add(name) || !links.TryAdd(Number(r,0,1,int.MaxValue),link))
                    throw new ArgumentException("连接名称或编号重复");
            }
            foreach (var r in Rows("采集设备", DeviceHeaders))
            {
                var d = new TclIotDevice
                {
                    ConnectionId = Number(r,0,1,int.MaxValue), Name = Required(Text(r,2),128,"设备名称"),
                    TenantMark = Required(Text(r,3),64,"租户标识"), ModelMark = Required(Text(r,4),64,"模型标识"),
                    DeviceMark = Required(Text(r,5),128,"设备标识"), PlatformDeviceId = PlatformId(r,6),
                    PollIntervalSeconds = Number(r,7,3,3600), Enabled = Flag(r,8)
                };
                if (!links.TryGetValue(d.ConnectionId,out var link) || link.Name != Text(r,1))
                    throw new ArgumentException("连接编号和名称与平台连接表不符");
                if (!devices.TryAdd(Key(d.TenantMark,d.DeviceMark),new(d,Number(r,9,0,10000),Number(r,10,0,10000),r.RowNum+1)))
                    throw new ArgumentException("租户和设备标识重复");
            }
            for (int i=1; i<=book.NumberOfSheets-2; i++)
            foreach (var r in Rows(i==1 ? "采集参数" : $"采集参数-{i}",ParameterHeaders))
            {
                if (!devices.TryGetValue(Key(Text(r,1),Text(r,3)),out var input) ||
                    input.Device.ConnectionId != Number(r,0,1,int.MaxValue) || input.Device.ModelMark != Text(r,2) ||
                    input.Device.PlatformDeviceId != PlatformId(r,4) || input.Device.TenantMark != Text(r,1) ||
                    input.Device.DeviceMark != Text(r,3)) throw new ArgumentException("找不到身份一致的采集设备");
                input.Fields.Add(new() { ParamMark = ParameterMark(r.GetCell(5)?.ToString()),
                    DisplayName = Text(r,6), ValueType = Text(r,7), Missing = Text(r,8) is "失效-是" or "失效-否",
                    Enabled = Text(r,8) switch { "失效-是" => true, "失效-否" => false, _ => Flag(r,8) } });
            }
            if (book.NumberOfSheets < 3 || links.Count == 0) throw new ArgumentException("缺少采集参数表或平台连接");
            foreach (var input in devices.Values)
            {
                location = $"采集设备 第 {input.Row} 行";
                input.Validate();
            }
        }
        catch (ArgumentException e) { throw new ArgumentException($"{location}，{e.Message}"); }
        catch (Exception e) when (e is not OperationCanceledException)
        { throw new ArgumentException($"{location} 无法读取，请使用系统导出的 .xlsx 文件"); }

        using var db = Db;
        var commit = !string.IsNullOrEmpty(confirmation);
        if (commit) await db.Ado.BeginTranAsync(System.Data.IsolationLevel.Serializable);
        try
        {
            var current = await db.Queryable<TclIotConnection>().Select(x => new TclIotConnection
                { Id=x.Id, Name=x.Name, Enabled=x.Enabled }).ToListAsync();
            foreach (var (id,link) in links.ToArray())
            {
                var matches = current.Where(x => x.Name.Equals(link.Name,StringComparison.OrdinalIgnoreCase)).ToArray();
                if (matches.Length > 1) throw new ArgumentException($"本地连接 {link.Name} 重名，请先区分名称");
                if (matches.Length == 1) links[id] = matches[0];
            }
            var existing = (await db.Queryable<TclIotDevice>().Select(x => new TclIotDevice
                { TenantMark=x.TenantMark, DeviceMark=x.DeviceMark, ModelMark=x.ModelMark, PlatformDeviceId=x.PlatformDeviceId })
                .ToListAsync()).ToDictionary(d => Key(d.TenantMark,d.DeviceMark),StringComparer.OrdinalIgnoreCase);
            var added = new List<ImportDevice>();
            foreach (var (key,input) in devices)
            {
                var d = input.Device;
                if (!existing.TryGetValue(key,out var old)) added.Add(input);
                else if (d.ModelMark != old.ModelMark || d.PlatformDeviceId != old.PlatformDeviceId)
                    throw new ArgumentException($"采集设备第 {input.Row} 行，{d.DeviceMark} 与本地模型或平台 ID 冲突");
            }
            var plan = new { digest, links=links.Select(x=>new { x.Key,x.Value.Id,x.Value.Enabled }), rows=added.Select(x=>x.Row) };
            var hash = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(plan)));
            var fresh = links.Values.Where(x=>x.Id==0).ToArray();
            var result = new ImportResult(hash,fresh.Select(x=>x.Name).ToArray(),added.Count,devices.Count-added.Count,
                added.Sum(x=>x.Fields.Count),added.Count(x=>x.Device.Enabled && links[x.Device.ConnectionId].Enabled),
                links.Values.Where(x=>x.Id!=0).Select(x=>x.Name).ToArray());
            if (!commit) return result;
            if (hash != confirmation) throw new ArgumentException("配置已变化，请重新选择文件预览");
            foreach (var link in fresh)
                link.Id = await db.Insertable(link).ExecuteReturnIdentityAsync();
            foreach (var item in added) item.Device.ConnectionId = links[item.Device.ConnectionId].Id;
            foreach (var batch in added.Chunk(50))
            {
                token.ThrowIfCancellationRequested();
                await db.Insertable(batch.Select(x=>x.Device).ToArray()).ExecuteCommandAsync();
            }
            await db.Ado.CommitTranAsync();
            return result;
        }
        catch
        {
            if (commit) await db.Ado.RollbackTranAsync();
            throw;
        }
    }
}
