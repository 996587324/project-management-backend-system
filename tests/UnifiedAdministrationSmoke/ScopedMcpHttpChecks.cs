using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Reflection;
using System.Security.Claims;
using System.Text;
using Interface;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;
using Model.ProcessBoard;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

internal static class ScopedMcpHttpChecks
{
    internal static async Task RunAsync(ISystemApplicationService applications, IExternalToolService tools,
        string userId, ProcessBoardDefinition readOnlyLine)
    {
        const string session = "scoped-mcp-http-session";
        await applications.RegisterSessionAsync(userId, session);
        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes("isolated-process-mcp-test-key-0123456789"));
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(applications);
        builder.Services.AddSingleton(tools);
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddAuthentication("ScopedSmoke").AddJwtBearer("ScopedSmoke", options =>
        {
            options.MapInboundClaims = false;
            options.TokenValidationParameters = new TokenValidationParameters
            {
                ValidIssuer = "isolated-test", ValidAudience = Service.SystemApplicationService.McpAudience,
                IssuerSigningKey = key, ValidateIssuer = true, ValidateAudience = true,
                ValidateLifetime = true, ValidateIssuerSigningKey = true, ClockSkew = TimeSpan.Zero
            };
        });
        builder.Services.AddAuthorization(options => options.AddPolicy("McpAccess", policy =>
            policy.AddAuthenticationSchemes("ScopedSmoke").RequireAuthenticatedUser()));
        var handlers = typeof(calmadmin.Controllers.SystemApplicationsController).Assembly
            .GetType("calmadmin.Controllers.ExternalTools.ExternalMcpV2Handlers")!;
        var list = handlers.GetMethod("ListToolsAsync", BindingFlags.Static | BindingFlags.NonPublic)!;
        var call = handlers.GetMethod("CallToolAsync", BindingFlags.Static | BindingFlags.NonPublic)!;
        builder.Services.AddMcpServer().WithHttpTransport(options => options.Stateless = true)
            .WithListToolsHandler((request, cancellation) => (ValueTask<ListToolsResult>)list.Invoke(null, [request, cancellation])!)
            .WithCallToolHandler((request, cancellation) => (ValueTask<CallToolResult>)call.Invoke(null, [request, cancellation])!);
        await using var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapMcp("/mcp/process-board").RequireAuthorization("McpAccess");
        await app.StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        client.DefaultRequestHeaders.Accept.ParseAdd("application/json, text/event-stream");
        using (var response = await Rpc("tools/list", new { }))
            Check(response.StatusCode == HttpStatusCode.Unauthorized, "process MCP HTTP endpoint rejects anonymous access");
        var token = new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(
            "isolated-test", Service.SystemApplicationService.McpAudience,
            [new("Id", userId), new("Name", "scoped-process-user"), new("SessionId", session),
             new("AppCode", "B"), new("TokenPurpose", "mcp")],
            expires: DateTime.UtcNow.AddMinutes(10), signingCredentials: new(key, SecurityAlgorithms.HmacSha256)));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using (var response = await Rpc("tools/list", new { }))
        {
            var body = await response.Content.ReadAsStringAsync();
            Check(response.IsSuccessStatusCode && body.Contains("process.definitions") && body.Contains("process.save"),
                "actual MCP SDK lists tools using the authenticated user");
        }
        using (var response = await Rpc("tools/call", new
        {
            name = "process.save",
            arguments = new { confirm = true, definition = readOnlyLine }
        }))
        {
            var body = await response.Content.ReadAsStringAsync();
            Check(response.IsSuccessStatusCode && body.Contains("\"isError\":true"),
                "actual MCP SDK rejects editing a read-only line");
        }
        using (var response = await Rpc("tools/call", new { name = "production.line-runtime", arguments = new { lineCode = "anything" } }))
        {
            var body = await response.Content.ReadAsStringAsync();
            Check(response.IsSuccessStatusCode && body.Contains("\"isError\":true"),
                "process MCP route cannot invoke unrelated external tools");
        }
        await app.StopAsync();

        Task<HttpResponseMessage> Rpc(string method, object parameters) => client.PostAsJsonAsync("/mcp/process-board",
            new { jsonrpc = "2.0", id = Guid.NewGuid().ToString("N"), method, @params = parameters });
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
        Console.WriteLine("PASS " + message);
    }
}
