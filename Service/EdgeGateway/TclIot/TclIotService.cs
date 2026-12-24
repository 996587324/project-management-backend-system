using System.Text.Json;
using Interface;
using Microsoft.Extensions.Logging;
using Microsoft.AspNetCore.DataProtection;
using Model.EdgeGateway;
using SqlSugar;

namespace Service;

public sealed partial class TclIotService(SqlSugarScope scope, IDataProtectionProvider protection, TclIotClient client,
    ITclIotLoginProvider? loginProvider = null, ILogger<TclIotService>? logger = null, EdgeSourceRouter? router = null)
{
    private IDataProtector Protector => protection.CreateProtector("CalmAdmin.TclIot.Token.v1");
    private IDataProtector PasswordProtector => protection.CreateProtector("CalmAdmin.TclIot.Password.v1");
    private ISqlSugarClient Db => scope.GetConnection("calmadmin").CopyNew();
    public static List<TclIotParameter> Parameters(TclIotDevice device) =>
        JsonSerializer.Deserialize<List<TclIotParameter>>(device.ParametersJson) ?? [];

    public async Task<object> ConnectionsAsync()
    {
        using var db = Db;
        var rows = await db.Queryable<TclIotConnection>().OrderBy(x => x.Id).ToListAsync();
        return rows.Select(x => new
        {
            x.Id, x.Name, x.Enabled, x.Version, x.AuthStatus, HasToken = x.ProtectedToken.Length > 0,
            AutoRenew = x.AutoRenew == true, x.LoginUser, HasPassword = !string.IsNullOrEmpty(x.ProtectedPassword),
            RefreshIntervalMinutes = x.RefreshIntervalMinutes ?? 90, x.NextRefreshAtUtc, x.LastRefreshAtUtc,
            x.RefreshStatus, x.RefreshError
        }).ToArray();
    }

    public async Task<int> SaveConnectionAsync(TclIotConnectionSave input)
    {
        using var db = Db;
        var name = Required(input.Name, 128, "连接名称");
        var token = input.Token?.Trim();
        if (token?.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) == true) token = token[7..].Trim();
        if (token?.Any(char.IsWhiteSpace) == true || token?.Length > 8192) throw new ArgumentException("凭证格式不正确");
        var row = input.Id == 0 ? new TclIotConnection() :
            await db.Queryable<TclIotConnection>().InSingleAsync(input.Id) ?? throw new ArgumentException("连接不存在");
        row.Name = name;
        row.Enabled = input.Enabled;
        if (input.AutoRenew.HasValue) row.AutoRenew = input.AutoRenew;
        if (input.LoginUser != null)
        {
            var user = input.LoginUser.Trim();
            if (user.Length > 128 || user.Any(char.IsControl)) throw new ArgumentException("登录账号格式不正确");
            // 更换账号时禁止继续使用另一个账号的密码。
            if (user != row.LoginUser) row.ProtectedPassword = null;
            row.LoginUser = user;
        }
        if (!string.IsNullOrEmpty(input.LoginPassword))
        {
            if (input.LoginPassword.Length > 1024) throw new ArgumentException("密码长度超过限制");
            row.ProtectedPassword = PasswordProtector.Protect(input.LoginPassword);
        }
        if (input.RefreshIntervalMinutes.HasValue) row.RefreshIntervalMinutes = input.RefreshIntervalMinutes;
        if (row.RefreshIntervalMinutes is < 15 or > 120) throw new ArgumentException("更新间隔必须在 15 到 120 分钟之间");
        if (row.AutoRenew == true && (string.IsNullOrWhiteSpace(row.LoginUser) || string.IsNullOrEmpty(row.ProtectedPassword)))
            throw new ArgumentException("自动更新令牌需要配置平台账号和密码");
        row.NextRefreshAtUtc = row.AutoRenew == true && row.Enabled ? DateTime.UtcNow : null;
        row.RefreshStatus = row.AutoRenew == true ? "Pending" : "Disabled";
        row.RefreshError = null;
        if (!string.IsNullOrEmpty(token)) { row.ProtectedToken = Protector.Protect(token); row.AuthStatus = "NotTested"; }
        if (row.Enabled && row.ProtectedToken.Length == 0 && row.AutoRenew != true) throw new ArgumentException("启用连接前请填写凭证或配置自动登录");
        if (row.Id == 0) return await db.Insertable(row).ExecuteReturnIdentityAsync();
        row.Version = input.Version + 1;
        if (await db.Updateable(row).UpdateColumns(x => new
        {
            x.Name, x.Enabled, x.ProtectedToken, x.AuthStatus, x.AutoRenew, x.LoginUser, x.ProtectedPassword,
            x.RefreshIntervalMinutes, x.NextRefreshAtUtc, x.RefreshStatus, x.RefreshError, x.Version
        }).Where(x => x.Id == input.Id && x.Version == input.Version).ExecuteCommandAsync() != 1)
            throw new InvalidOperationException("连接已被修改，请刷新后重试");
        return row.Id;
    }

    public async Task<object> DevicesAsync(int page, string? keyword)
    {
        using var db = Db;
        RefAsync<int> total = 0;
        var rows = await db.Queryable<TclIotDevice>()
            .WhereIF(!string.IsNullOrWhiteSpace(keyword), x => x.Name.Contains(keyword!) || x.DeviceMark.Contains(keyword!))
            .OrderBy(x => x.Id).ToPageListAsync(Math.Max(1, page), 30, total);
        // 不把租约和参数配置中的内部状态当成用户凭据。
        return new { Records = rows, Total = (int)total, Current = Math.Max(1, page), Size = 30 };
    }

    public async Task<int> SaveDeviceAsync(TclIotDeviceSave input)
    {
        using var db = Db;
        if (!await db.Queryable<TclIotConnection>().AnyAsync(x => x.Id == input.ConnectionId)) throw new ArgumentException("请选择有效连接");
        var row = input.Id == 0 ? new TclIotDevice() :
            await db.Queryable<TclIotDevice>().InSingleAsync(input.Id) ?? throw new ArgumentException("设备不存在");
        var tenant = Required(input.TenantMark, 64, "租户标识");
        var model = Required(input.ModelMark, 64, "模型标识");
        var mark = Required(input.DeviceMark, 128, "设备标识");
        var platformId = Required(input.PlatformDeviceId, 64, "平台设备 ID");
        if (input.PollIntervalSeconds is < 3 or > 3600) throw new ArgumentException("采集间隔必须在 3 到 3600 秒之间");
        if (await db.Queryable<TclIotDevice>().AnyAsync(x => x.Id != input.Id && x.TenantMark == tenant && x.DeviceMark == mark))
            throw new ArgumentException("该租户设备已配置采集");
        if (row.Id != 0 && (row.TenantMark != tenant || row.DeviceMark != mark || row.ModelMark != model || row.PlatformDeviceId != platformId))
            throw new ArgumentException("已保存的设备身份不能修改，请停用后新增其他设备");
        row.Name = Required(input.Name, 128, "设备名称");
        row.TenantMark = tenant; row.ModelMark = model; row.DeviceMark = mark; row.PlatformDeviceId = platformId;
        row.ConnectionId = input.ConnectionId; row.PollIntervalSeconds = input.PollIntervalSeconds;
        if (input.Enabled && !Parameters(row).Any(x => x.Enabled && !x.Missing)) throw new ArgumentException("请先同步参数并选择采集字段，再启用设备");
        row.Enabled = input.Enabled;
        row.NextPollAtUtc = DateTime.UtcNow;
        if (row.Id == 0) return await db.Insertable(row).ExecuteReturnIdentityAsync();
        // 不覆盖工作线程的统计、租约和最近成功时间；版本变更让正在执行的旧请求放弃提交。
        if (await db.Updateable<TclIotDevice>().SetColumns(x => new TclIotDevice
        {
            Name = row.Name, ConnectionId = row.ConnectionId, Enabled = row.Enabled,
            NextCatalogAtUtc = SqlFunc.IsNull(x.NextCatalogAtUtc, row.NextPollAtUtc),
            PollIntervalSeconds = row.PollIntervalSeconds, NextPollAtUtc = row.NextPollAtUtc, Version = input.Version + 1
        }).Where(x => x.Id == input.Id && x.Version == input.Version).ExecuteCommandAsync() != 1)
            throw new InvalidOperationException("设备配置已变化，请刷新后重试");
        return row.Id;
    }

    public async Task<TclIotDevice> DeviceAsync(int id)
    {
        using var db = Db;
        return await db.Queryable<TclIotDevice>().InSingleAsync(id) ?? throw new ArgumentException("设备不存在");
    }

    private async Task<TclIotConnection> ConnectionAsync(int id)
    {
        using var db = Db;
        var row = await db.Queryable<TclIotConnection>().InSingleAsync(id);
        if (row is not { Enabled: true } || row.ProtectedToken.Length == 0) throw new InvalidOperationException("连接已停用或未配置凭证");
        return row;
    }

    private string Token(TclIotConnection row)
    {
        try { return Protector.Unprotect(row.ProtectedToken); }
        catch { throw new InvalidOperationException("采集凭证无法解密，请重新保存凭证并检查服务器密钥存储"); }
    }

    private async Task SetAuthAsync(TclIotConnection connection, string status)
    {
        using var db = Db;
        if (status == "Expired")
        {
            // 首次失效提前更新；其他设备的相同 401 不得反复重置退避时间或人工处理状态。
            var now = DateTime.UtcNow;
            await db.Updateable<TclIotConnection>().SetColumns(x => x.NextRefreshAtUtc == now)
                .Where(x => x.Id == connection.Id && x.Version == connection.Version && x.AuthStatus != "Expired" &&
                    x.AutoRenew == true && x.RefreshStatus != "NeedsInteraction" && x.RefreshStatus != "NeedsCredentials")
                .ExecuteCommandAsync();
        }
        await db.Updateable<TclIotConnection>().SetColumns(x => x.AuthStatus == status)
            .Where(x => x.Id == connection.Id && x.Version == connection.Version).ExecuteCommandAsync();
    }

    private async Task<List<TclIotParameter>> FetchCatalogAsync(TclIotDevice device, CancellationToken cancellationToken)
    {
        var connection = await ConnectionAsync(device.ConnectionId);
        var parameters = new Dictionary<string, TclIotParameter>(StringComparer.Ordinal);
        try
        {
            var complete = false;
            int? expected = null;
            for (var page = 1; page <= 100; page++)
            {
                var data = await client.ReadAsync(Token(connection), device,
                    "/api/ruban-device/deviceParam/list?dataOrigin=0&searchKey=paramName&keyword=&limit=100&pageNo=" + page +
                    "&orderBy=&orderType=&deviceId=" + Uri.EscapeDataString(device.PlatformDeviceId), null, cancellationToken);
                if (!data.TryGetProperty("records", out var records) || records.ValueKind != JsonValueKind.Array ||
                    !data.TryGetProperty("total", out var count) || !int.TryParse(count.ToString(), out var total) || total < 1 || total > 10000)
                    throw new InvalidOperationException("参数目录结构或参数总数不正确");
                expected ??= total;
                if (expected != total) throw new InvalidOperationException("同步期间平台参数数量发生变化，请稍后重试");
                var previousCount = parameters.Count;
                foreach (var item in records.EnumerateArray())
                {
                    var mark = ParameterMark(item.GetProperty("paramMark").GetString());
                    if (parameters.ContainsKey(mark)) throw new InvalidOperationException("参数目录有重复标识");
                    parameters[mark] = new TclIotParameter
                    {
                        ParamMark = mark, DisplayName = mark,
                        ValueType = item.GetProperty("paramType").ToString() switch
                        { "5" => "Boolean", "1" => "Number", "2" => "DateTime", _ => "String" }
                    };
                }
                if (parameters.Count > total) throw new InvalidOperationException("参数目录总数异常");
                if (parameters.Count == total) { complete = true; break; }
                if (parameters.Count == previousCount) throw new InvalidOperationException("参数目录分页未返回完整数据");
            }
            if (!complete) throw new InvalidOperationException("参数目录超过分页限制");
            await SetAuthAsync(connection, "Valid");
            return parameters.Values.ToList();
        }
        catch (TclIotAuthenticationException)
        {
            await SetAuthAsync(connection, "Expired");
            if (connection.AutoRenew == true) throw new TclIotAuthenticationException("TCL 认证已失效，请查看连接的自动更新状态");
            throw;
        }
    }

    private static void ValidateParameters(List<TclIotParameter> parameters)
    {
        if (parameters == null || parameters.Count is < 1 or > 10000)
            throw new ArgumentException("参数列表为空、重复或超过限制");
        foreach (var item in parameters)
        {
            item.ParamMark = ParameterMark(item.ParamMark);
            item.DisplayName = Required(item.DisplayName, 128, "显示名称");
            if (item.ValueType is not ("Boolean" or "Number" or "DateTime" or "String" or "Object" or "Array")) throw new ArgumentException("参数类型不正确");
        }
        if (parameters.Select(x => x.ParamMark).Distinct(StringComparer.Ordinal).Count() != parameters.Count)
            throw new ArgumentException("参数标识重复");
    }

    public async Task SaveParametersAsync(int id, TclIotParameterSave input)
    {
        ValidateParameters(input.Parameters);
        using var db = Db;
        var device = await db.Queryable<TclIotDevice>().InSingleAsync(id) ?? throw new ArgumentException("设备不存在");
        var prior = Parameters(device).ToDictionary(x => x.ParamMark, StringComparer.Ordinal);
        foreach (var parameter in input.Parameters)
            if (prior.TryGetValue(parameter.ParamMark, out var saved)) parameter.Missing = saved.Missing;
        var enabled = device.Enabled && input.Parameters.Any(x => x.Enabled && !x.Missing);
        var json = JsonSerializer.Serialize(input.Parameters);
        if (await db.Updateable<TclIotDevice>().SetColumns(x => new TclIotDevice
        { ParametersJson = json, Enabled = enabled, Version = input.Version + 1 }).Where(x => x.Id == id && x.Version == input.Version).ExecuteCommandAsync() != 1)
            throw new InvalidOperationException("参数配置已变化，请刷新后重试");
    }

    public async Task<List<TclIotRecentSnapshot>> RecentAsync(int id)
    {
        using var db = Db;
        return await db.Queryable<TclIotRecentSnapshot>().Where(x => x.DeviceId == id).OrderByDescending(x => x.FetchedAtUtc).ToListAsync();
    }

    // 平台按原始标识精确查值，部分设备的字段名带有前导空格。
    private static string ParameterMark(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 128 || value.Any(char.IsControl))
            throw new ArgumentException("参数标识为空或格式不正确");
        return value;
    }

    private static string Required(string? value, int length, string name)
    {
        value = value?.Trim() ?? "";
        if (value.Length == 0 || value.Length > length || value.Any(char.IsControl)) throw new ArgumentException(name + "为空或格式不正确");
        return value;
    }
}
