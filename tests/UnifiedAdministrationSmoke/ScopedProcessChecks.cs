using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using Interface;
using Microsoft.Extensions.Configuration;
using Model.ExternalTools;
using Model.ProcessBoard;
using Model.SystemApplications;
using Model.User;
using Service;
using SqlSugar;

internal static class ScopedProcessChecks
{
    internal static async Task RunAsync(SqlSugarScope scope, SystemApplicationService applications, ClaimsPrincipal admin)
    {
        var db = scope.GetConnectionScope("calmadmin");
        var before = await db.Queryable<SysRoleApplicationEntity>().ToListAsync();
        db.DbMaintenance.DropColumn("SysRoleApplication", "ScopeJson");
        db.DbMaintenance.DropColumn("SysRoleApplication", "ResourceGroupId");
        await SystemApplicationSchema.InitializeAsync(db);
        await SystemApplicationSchema.InitializeAsync(db);
        var upgraded = await db.Queryable<SysRoleApplicationEntity>().ToListAsync();
        Check(upgraded.Count == before.Count && upgraded.All(x => x.ScopeJson == null && x.ResourceGroupId == null),
            "old role bindings migrate repeatedly with nullable resource overrides");
        await ProcessBoardSchema.InitializeAsync(db);
        var formulas = DispatchProxy.Create<IProcessFormulaService, ScopedUnusedService>();
        var push = DispatchProxy.Create<IEdgeDeviceCardPushService, ScopedUnusedService>();
        var board = new ProcessBoardService(scope, formulas, push);
        var owner = new ApplicationAccessContext
        {
            UserId = "owner", AppCode = "B", AllResources = true, Permissions = new(StringComparer.OrdinalIgnoreCase) { "*" }
        };
        var region = await board.SaveAsync(owner, new() { Code = "scope-region", Name = "Scope region" });
        var first = await board.SaveAsync(owner, new()
        {
            Kind = "Line", ParentId = region.Id, Code = "scope-first", Name = "First line",
            Devices = [new() { TenantMark = "tenant", DeviceMark = "first" }],
            Fields = [new() { Code = "text", Name = "Text", FixedText = "first" }]
        });
        var second = await board.SaveAsync(owner, new()
        {
            Kind = "Line", ParentId = region.Id, Code = "scope-second", Name = "Second line",
            Devices = [new() { TenantMark = "tenant", DeviceMark = "second" }],
            Fields = [new() { Code = "text", Name = "Text", FixedText = "second" }]
        });
        foreach (var code in new[] { "R_SCOPE_EDIT", "R_SCOPE_READ" })
            await db.Insertable(new SysRole
            {
                roleCode = code, roleName = code, description = "", permissionKeys = "", enabled = true, createTime = DateTime.Now
            }).ExecuteCommandAsync();
        var edit = await applications.SaveTemplateAsync(admin, new()
        {
            Name = "Scoped edit", Grant = new() { AppCode = "AB", Permissions = ["ProcessBoardConfig"], McpScopes = ["process.read", "process.write"] }
        });
        var read = await applications.SaveTemplateAsync(admin, new()
        {
            Name = "Scoped read", Grant = new() { AppCode = "B", Permissions = ["ProcessBoard"], McpScopes = ["process.read", "process.write"] }
        });
        var group = await applications.SaveResourceGroupAsync(admin, new()
        {
            Name = "First line resources", AppCode = "B",
            Scope = new() { LineCodes = [$"process:{first.Id}"], SourceKeys = ["tenant|first"] }
        });
        await applications.SaveRoleApplicationsAsync(admin, "R_SCOPE_EDIT",
            [new() { AppCode = "A" }, new() { AppCode = "B", TemplateId = edit.Id, ResourceGroupId = group.Id }]);
        await applications.SaveRoleApplicationsAsync(admin, "R_SCOPE_READ",
            [new() { AppCode = "A" }, new() { AppCode = "B", TemplateId = read.Id,
                Scope = new() { LineCodes = [$"process:{second.Id}"], SourceKeys = ["tenant|second"] } }]);
        var userId = await applications.SaveAccountAsync(admin, new()
        {
            Create = true, Account = new() { userName = "scoped-process-user", password = "offline", roles = ["R_SCOPE_EDIT", "R_SCOPE_READ"], enabled = true }
        });
        var access = await applications.GetChannelAccessAsync(userId, "B");
        Check(access.GrantRules?.Count == 2, "resolved access retains separate operation and resource rules");
        var definitions = await board.GetDefinitionsAsync(access);
        Check(definitions.Any(x => x.Id == first.Id && x.CanConfigure == true) &&
            definitions.Any(x => x.Id == second.Id && x.CanConfigure == false),
            "normal definitions list allows first-line edit and second-line read");
        var sources = JsonSerializer.SerializeToElement(await applications.GetGrantSourcesAsync(admin, userId));
        var descriptions = sources.GetProperty("Applications").EnumerateArray().Single(x =>
            x.GetProperty("AppCode").GetString() == "B").GetProperty("ProcessDescriptions");
        Check(descriptions.GetArrayLength() == 2 && descriptions.ToString().Contains("First line") &&
            descriptions.ToString().Contains("Second line"), "account preview explains operations with readable line names");
        first.Name = "Edited first line";
        first = await board.SaveAsync(access, first);
        Check(first.Version == 2, "normal save entry edits authorized first line");
        await Denied(() => board.SaveAsync(access, second), "read role cannot borrow edit action for second line");
        var changed = ProcessBoardService.Read(await db.Queryable<ProcessBoardConfigEntity>().InSingleAsync(first.Id));
        changed.Devices.Add(new() { TenantMark = "tenant", DeviceMark = "second" });
        await Denied(() => board.SaveAsync(access, changed), "save cannot borrow another role's data sources");
        var lineAccess = ProcessBoardAccess.ForLine(ProcessBoardAccess.ForOperation(access), first.Id);
        try
        {
            ProcessBoardAccess.RequireField(lineAccess, new() { Source = new() { TenantMark = "tenant", DeviceMark = "second", SourcePath = "/v" } });
            throw new Exception("source permission crossed lines");
        }
        catch (UnauthorizedAccessException) { Check(true, "runtime field evaluation binds sources to the same line grant"); }
        var sameLine = new ApplicationAccessContext
        {
            GrantRules = access.GrantRules!.Append(new ApplicationGrantDto
            {
                Permissions = ["ProcessBoardConfig"], LineCodes = [$"process:{first.Id}"], SourceKeys = ["tenant\u001fsecond"]
            }).ToList()
        };
        ProcessBoardAccess.RequireField(ProcessBoardAccess.ForLine(ProcessBoardAccess.ForOperation(sameLine, true), first.Id),
            new() { Source = new() { TenantMark = "tenant", DeviceMark = "first", SourcePath = "/v" },
                Variables = new() { ["other"] = new() { TenantMark = "tenant", DeviceMark = "second", SourcePath = "/v" } } });
        Check(true, "separate grants for the same line and operation can combine authorized sources");
        await board.GetHistoryAsync(access, second.Id, "text", DateTime.Now.AddHours(-1), DateTime.Now, 1, 30, false);
        Check(true, "read-only second-line history is accessible");
        var external = new ExternalToolService(scope, null!, null!, null!, null!, null!,
            new ConfigurationBuilder().Build(), processBoard: board, applications: applications);
        var caller = new ExternalToolCallerContext
        {
            IsProcessBoardAccess = true, UserId = userId, AppCode = "B", ClientId = "scoped-test",
            Scopes = new(StringComparer.OrdinalIgnoreCase) { "process.read", "process.write" }
        };
        Check(external.GetDefinitions(new() { IsDirectAccess = true }).All(x => !x.Name.StartsWith("process.")),
            "process tools are absent from anonymous MCP catalog");
        var json = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        var denied = await external.ExecuteAsync("process.save", JsonSerializer.SerializeToElement(new { confirm = true, definition = second }, json), caller, "scope-denied");
        Check(!denied.Success, "MCP save enforces action and resource pairing");
        var listed = await external.ExecuteAsync("process.definitions", JsonSerializer.SerializeToElement(new { }), caller, "scope-list");
        Check(listed.Success && ((List<ProcessBoardDefinition>)listed.Data!).Count(x => x.Kind == "Line") == 2,
            "authenticated MCP list uses both permitted line grants");
        await ScopedMcpHttpChecks.RunAsync(applications, external, userId, second);
        var export = await external.ExecuteAsync("process.export-create", JsonSerializer.SerializeToElement(new
        {
            confirm = true, cardId = first.Id, fieldCode = "text",
            start = DateTimeOffset.Now.AddHours(-1).ToString("O"), end = DateTimeOffset.Now.ToString("O")
        }), caller, "scope-export");
        Check(export.Success, "MCP export uses ordinary authorized export path");
        var exportId = JsonSerializer.SerializeToElement(export.Data).GetProperty("Id").GetInt64();
        group.Scope = new();
        try { await applications.SaveResourceGroupAsync(admin, group); throw new Exception("unconfirmed group publication"); }
        catch (ArgumentException) { Check(true, "resource group publication requires confirmation"); }
        group.ConfirmPublish = true;
        await applications.SaveResourceGroupAsync(admin, group);
        var revoked = await applications.GetChannelAccessAsync(userId, "B");
        Check(!(await board.GetDefinitionsAsync(revoked)).Any(x => x.Id == first.Id),
            "published resource change revokes first line on next request");
        await Denied(() => board.GetExportAsync(revoked, exportId), "previous export is inaccessible after resource revocation");
        var stale = await external.ExecuteAsync("process.export-status", JsonSerializer.SerializeToElement(new { id = exportId }), caller, "scope-revoked");
        Check(!stale.Success, "MCP rechecks live grants rather than reusing old caller scopes");
        var revisions = JsonSerializer.SerializeToElement(await applications.GetAuthorizationRevisionsAsync(admin, "resource-group", group.Id));
        Check(revisions.GetArrayLength() == 2, "resource group preserves original and published revisions");
        var original = revisions.EnumerateArray().Single(x => x.GetProperty("Version").GetInt32() == 1);
        var restored = JsonSerializer.Deserialize<ApplicationResourceGroupDto>(original.GetProperty("DefinitionJson").GetString()!)!;
        restored.Version = group.Version;
        restored.ConfirmPublish = true;
        await applications.SaveResourceGroupAsync(admin, restored);
        var recovered = await applications.GetChannelAccessAsync(userId, "B");
        Check((await board.GetDefinitionsAsync(recovered)).Any(x => x.Id == first.Id && x.CanConfigure == true),
            "republication of a historical resource scope restores authorized access");
        await applications.SaveRoleApplicationsAsync(admin, "R_SCOPE_READ",
            [new() { AppCode = "A" }, new() { AppCode = "B", TemplateId = read.Id, Scope = new() { AllResources = true } }]);
        var broadRead = await applications.GetChannelAccessAsync(userId, "B");
        await Denied(() => board.SaveAsync(broadRead, second), "unrestricted read role cannot lend all-resources access to an edit role");
    }

    private static async Task Denied(Func<Task> action, string message)
    {
        try { await action(); throw new Exception("Expected authorization rejection"); }
        catch (UnauthorizedAccessException) { Check(true, message); }
    }
    private static void Check(bool success, string message)
    {
        if (!success) throw new Exception(message);
        Console.WriteLine("PASS " + message);
    }
}

public class ScopedUnusedService : DispatchProxy
{
    protected override object? Invoke(MethodInfo? method, object?[]? args) =>
        throw new InvalidOperationException("Test prohibits external operations: " + method?.Name);
}
