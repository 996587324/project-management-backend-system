using System.Text.Json;
using Interface;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Model.ExternalTools;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Model.WorkTasks;
using calmadmin.WorkTasks;

namespace calmadmin.Controllers.ExternalTools;

/// <summary>
/// 标准 MCP SDK 的动态工具适配层。
/// 工具定义、参数校验、显式确认和审计均继续由 ExternalToolService 负责，
/// 此处只处理 MCP 协议对象与内部工具模型之间的转换。
/// </summary>
internal static class ExternalMcpV2Handlers
{
    internal static async ValueTask<ListToolsResult> ListToolsAsync(
        RequestContext<ListToolsRequestParams> request,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var services = request.Services ?? throw new InvalidOperationException("MCP 请求服务上下文不可用");
        if (services.GetService<IHttpContextAccessor>()?.HttpContext?.Items[typeof(WorkActor)] is WorkActor workActor)
            return WorkTaskMcpTools.List(workActor);
        var caller = await GetCallerAsync(services);
        var service = services.GetRequiredService<IExternalToolService>();
        var tools = service.GetDefinitions(caller)
            .Select(definition => new Tool
            {
                Name = definition.Name,
                Title = definition.Title,
                Description = definition.Description,
                InputSchema = definition.InputSchema,
                Annotations = new ToolAnnotations
                {
                    ReadOnlyHint = definition.Name != "process.export-create" && !definition.RequiredScope.EndsWith(".write", StringComparison.OrdinalIgnoreCase),
                    IdempotentHint = definition.Name != "process.export-create" && !definition.RequiredScope.EndsWith(".write", StringComparison.OrdinalIgnoreCase),
                    OpenWorldHint = definition.RequiredScope is "clawbot.write" or "email.write"
                }
            })
            .ToList();

        return new ListToolsResult { Tools = tools };
    }

    internal static async ValueTask<CallToolResult> CallToolAsync(
        RequestContext<CallToolRequestParams> request,
        CancellationToken cancellationToken)
    {
        var services = request.Services ?? throw new InvalidOperationException("MCP 请求服务上下文不可用");
        if (services.GetService<IHttpContextAccessor>()?.HttpContext?.Items[typeof(WorkActor)] is WorkActor workActor)
            return await WorkTaskMcpTools.Call(services.GetRequiredService<IWorkTaskService>(), workActor, request.Params.Name ?? "", ToJsonElement(request.Params.Arguments), services.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>().CreateLogger("WorkTaskMcp"));
        var service = services.GetRequiredService<IExternalToolService>();
        var httpContext = services.GetService<IHttpContextAccessor>()?.HttpContext;
        var result = await service.ExecuteAsync(
            request.Params.Name ?? string.Empty,
            ToJsonElement(request.Params.Arguments),
            await GetCallerAsync(services),
            httpContext?.TraceIdentifier ?? Guid.NewGuid().ToString("N"),
            cancellationToken);

        var payload = result.Success ? result.Data : new { error = result.Message };
        return new CallToolResult
        {
            Content = new List<ContentBlock>
            {
                new TextContentBlock { Text = JsonSerializer.Serialize(payload) }
            },
            StructuredContent = result.Success && result.Data != null
                ? JsonSerializer.SerializeToElement(result.Data)
                : null,
            IsError = !result.Success
        };
    }

    private static Task<ExternalToolCallerContext> GetCallerAsync(IServiceProvider services)
    {
        var httpContext = services.GetService<IHttpContextAccessor>()?.HttpContext;
        if (httpContext == null) throw new UnauthorizedAccessException("MCP HTTP 调用上下文不可用");
        if (httpContext.Request.Path.StartsWithSegments("/mcp/process-board"))
            return CreateProcessCallerAsync(httpContext);
        return Task.FromResult(ExternalToolCallerContextFactory.CreateDirect(httpContext));
    }

    private static async Task<ExternalToolCallerContext> CreateProcessCallerAsync(HttpContext context)
    {
        if (context.User.Identity?.IsAuthenticated != true || context.User.FindFirst("TokenPurpose")?.Value != "mcp")
            throw new UnauthorizedAccessException("请使用本人当前系统的 MCP 专用凭证");
        var caller = await ExternalToolCallerContextFactory.CreateAuthenticatedAsync(context);
        var access = await context.RequestServices.GetRequiredService<ISystemApplicationService>().GetAccessAsync(context.User, true);
        caller.Scopes = new(StringComparer.OrdinalIgnoreCase);
        foreach (var (scope, write) in new[] { ("process.read", false), ("process.write", true) })
        {
            var operation = Service.ProcessBoardAccess.ForOperation(access, write, scope);
            if ((operation.McpScopes.Contains("*") || operation.McpScopes.Contains(scope)) &&
                (write ? operation.HasPermission("ProcessBoardConfig") :
                    operation.HasPermission("ProcessBoard") || operation.HasPermission("ProcessBoardConfig")))
                caller.Scopes.Add(scope);
        }
        caller.IsProcessBoardAccess = true;
        return caller;
    }

    private static JsonElement ToJsonElement(IDictionary<string, JsonElement>? arguments) =>
        JsonSerializer.SerializeToElement(arguments ?? new Dictionary<string, JsonElement>());
}
