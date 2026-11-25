using System.Text.Json;
using Model.ExternalTools;
using Model.ProcessBoard;

namespace Service;

public sealed partial class ExternalToolService
{
    private async Task<object> ExecuteProcessAsync(string name, JsonElement args, ExternalToolCallerContext caller)
    {
        if (!caller.IsProcessBoardAccess || caller.IsDirectAccess || string.IsNullOrWhiteSpace(caller.UserId) ||
            caller.AppCode is not ("A" or "B"))
            throw new UnauthorizedAccessException("工艺看板 MCP 需要当前用户的系统专用凭证");
        var board = _processBoard ?? throw new InvalidOperationException("工艺看板服务未注册");
        var applications = _applications ?? throw new InvalidOperationException("授权服务未注册");
        var write = name == "process.save";
        var scope = write ? "process.write" : "process.read";
        var current = await applications.GetChannelAccessAsync(caller.UserId, caller.AppCode);
        var access = ProcessBoardAccess.ForOperation(current, write, scope);
        if (!(access.McpScopes.Contains("*") || access.McpScopes.Contains(scope)) ||
            (write ? !access.HasPermission("ProcessBoardConfig") :
                !access.HasPermission("ProcessBoard") && !access.HasPermission("ProcessBoardConfig")))
            throw new UnauthorizedAccessException("当前系统的操作权限与 MCP 范围不匹配");
        switch (name)
        {
            case "process.definitions": return await board.GetDefinitionsAsync(access);
            case "process.runtime": return await board.GetRuntimeAsync(access, GetRequiredLong(args, "lineId"));
            case "process.history":
                return await board.GetHistoryAsync(access, GetRequiredLong(args, "cardId"), GetRequiredString(args, "fieldCode"),
                    ProcessDate(args, "start"), ProcessDate(args, "end"), GetBoundedInt(args, "page", 1, 1, 10000),
                    GetBoundedInt(args, "size", 30, 1, 100), GetOptionalBoolean(args, "events", false));
            case "process.save":
                var definition = args.GetProperty("definition").Deserialize<ProcessBoardDefinition>(
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                    ?? throw new ArgumentException("配置不能为空");
                return await board.SaveAsync(access, definition);
            case "process.export-create":
                return await board.CreateExportAsync(access, new ProcessExportRequest
                {
                    CardId = GetRequiredLong(args, "cardId"), FieldCode = GetRequiredString(args, "fieldCode"),
                    Start = ProcessDate(args, "start"), End = ProcessDate(args, "end"), Events = GetOptionalBoolean(args, "events", false)
                });
            default:
                var id = GetRequiredLong(args, "id");
                var status = JsonSerializer.SerializeToNode(await board.GetExportAsync(access, id),
                    new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase })!.AsObject();
                if (status["status"]?.GetValue<string>() == "Ready")
                    status["downloadUrl"] = $"/mcp/process-board/exports/{id}";
                return status;
        }
    }

    private static DateTime ProcessDate(JsonElement args, string name)
    {
        var text = GetRequiredString(args, name);
        if (!DateTimeOffset.TryParse(text, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out var value) ||
            !(text.EndsWith('Z') || text.LastIndexOf('+') > 9 || text.LastIndexOf('-') > 9))
            throw new ArgumentException("历史时间需包含时区，例如 +08:00");
        return TimeZoneInfo.ConvertTime(value, TimeZoneInfo.FindSystemTimeZoneById("Asia/Shanghai")).DateTime;
    }

    private const string ProcessLineSchema = """{"type":"object","properties":{"lineId":{"type":"integer","minimum":1}},"required":["lineId"],"additionalProperties":false}""";
    private const string ProcessIdSchema = """{"type":"object","properties":{"id":{"type":"integer","minimum":1}},"required":["id"],"additionalProperties":false}""";
    private const string ProcessSaveSchema = """{"type":"object","properties":{"definition":{"type":"object"},"confirm":{"type":"boolean","const":true}},"required":["definition","confirm"],"additionalProperties":false}""";
    private const string ProcessHistorySchema = """{"type":"object","properties":{"cardId":{"type":"integer","minimum":1},"fieldCode":{"type":"string","minLength":1},"start":{"type":"string"},"end":{"type":"string"},"events":{"type":"boolean"},"page":{"type":"integer","minimum":1},"size":{"type":"integer","minimum":1,"maximum":100}},"required":["cardId","fieldCode","start","end"],"additionalProperties":false}""";
    private const string ProcessExportSchema = """{"type":"object","properties":{"cardId":{"type":"integer","minimum":1},"fieldCode":{"type":"string","minLength":1},"start":{"type":"string"},"end":{"type":"string"},"events":{"type":"boolean"},"confirm":{"type":"boolean","const":true}},"required":["cardId","fieldCode","start","end","confirm"],"additionalProperties":false}""";
}
