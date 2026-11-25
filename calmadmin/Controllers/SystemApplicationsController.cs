using Interface;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Model.SystemApplications;

namespace calmadmin.Controllers;

[ApiController]
[Authorize]
[Route("api/system-applications")]
public sealed class SystemApplicationsController(ISystemApplicationService applications) : ControllerBase
{
    [AllowAnonymous]
    [HttpGet("entry-information")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> EntryInformation([FromServices] SqlSugar.SqlSugarScope scope,
        [FromServices] IConfiguration configuration, [FromQuery] string appCode = "A")
    {
        appCode = appCode.Trim().ToUpperInvariant();
        if (appCode is not ("A" or "B"))
            return BadRequest(new { code = 400, msg = "无效的系统编码", data = new { } });
        var db = scope.GetConnectionScope("calmadmin");
        var application = await db.Queryable<SysApplicationEntity>().FirstAsync(x => x.AppCode == "A" && x.Enabled);
        var target = appCode == "A" ? application
            : await db.Queryable<SysApplicationEntity>().FirstAsync(x => x.AppCode == appCode && x.Enabled);
        if (target == null)
            return NotFound(new { code = 404, msg = "系统不存在或已停用", data = new { } });
        var url = application?.EntryUrl;
        if (string.IsNullOrWhiteSpace(url))
        {
            var loginUrl = configuration["OAuth2:FrontendLoginUrl"];
            if (Uri.TryCreate(loginUrl, UriKind.Absolute, out var login))
                url = new UriBuilder(login) { Fragment = "/portal", Query = string.Empty }.Uri.AbsoluteUri;
        }
        // 控制台始终在 A；名称取请求的系统，不返回授权、账号或业务配置信息。
        return Success(new { appCode, portalUrl = url ?? string.Empty, displayName = target.DisplayName });
    }
    [HttpGet]
    public async Task<IActionResult> List() => Success(await applications.GetApplicationsAsync(User));

    [HttpGet("context")]
    public async Task<IActionResult> Context() => Success(await applications.GetAccessAsync(User));

    [HttpGet("session")]
    [Authorize(AuthenticationSchemes = "SessionStatus")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> Session() => Success(await applications.GetSessionActivityAsync(User));

    [HttpPost("activity")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> Activity([FromBody] SessionActivityRequest request) =>
        Success(await applications.GetSessionActivityAsync(User, request.IdleMilliseconds));

    [HttpPost("ticket")]
    public async Task<IActionResult> Ticket([FromBody] ApplicationTicketRequest request) =>
        Success(await applications.CreateTicketAsync(User, request));

    [AllowAnonymous]
    [HttpPost("redeem")]
    public async Task<IActionResult> Redeem([FromBody] ApplicationTicketRedeemRequest request) =>
        Success(await applications.RedeemTicketAsync(request));

    [HttpPost("logout")]
    public async Task<IActionResult> Logout()
    {
        await applications.RevokeSessionAsync(User);
        return Success(true);
    }

    [HttpGet("administration")]
    public async Task<IActionResult> Administration() => Success(await applications.GetAdministrationAsync(User));

    [HttpPost("configuration")]
    public async Task<IActionResult> Configuration([FromBody] SysApplicationEntity request)
    {
        await applications.SaveApplicationAsync(User, request);
        return Success(true);
    }

    [HttpGet("grants/{userId}")]
    public async Task<IActionResult> Grants(string userId) => Success(await applications.GetGrantsAsync(User, userId));

    [HttpPost("grants")]
    public async Task<IActionResult> SaveGrant([FromBody] ApplicationGrantDto request)
    {
        await applications.SaveGrantAsync(User, request);
        return Success(true);
    }

    [HttpPost("grants-batch")]
    public async Task<IActionResult> SaveGrants([FromBody] ApplicationGrantBatchDto request)
        => Success(await applications.SaveGrantsAsync(User, request));

    [HttpPost("accounts-save")]
    public async Task<IActionResult> SaveAccount([FromBody] UnifiedAccountSaveDto request)
        => Success(await applications.SaveAccountAsync(User, request));
    [HttpGet("grant-sources/{userId}")]
    public async Task<IActionResult> GrantSources(string userId)
        => Success(await applications.GetGrantSourcesAsync(User, userId));
    [HttpGet("grant-templates")]
    public async Task<IActionResult> Templates() => Success(await applications.GetTemplatesAsync(User));
    [HttpPost("grant-templates")]
    public async Task<IActionResult> SaveTemplate([FromBody] ApplicationTemplateDto request)
        => Success(await applications.SaveTemplateAsync(User, request));
    [HttpGet("grant-templates/{id}/impact")]
    public async Task<IActionResult> TemplateImpact(string id)
        => Success(await applications.GetTemplateImpactAsync(User, id));
    [HttpGet("resource-choices")]
    public async Task<IActionResult> ResourceChoices()
        => Success(await applications.GetResourceChoicesAsync(User));
    [HttpGet("authorization-revisions/{kind}/{id}")]
    public async Task<IActionResult> AuthorizationRevisions(string kind, string id)
        => Success(await applications.GetAuthorizationRevisionsAsync(User, kind, id));
    [HttpGet("resource-groups")]
    public async Task<IActionResult> ResourceGroups()
        => Success(await applications.GetResourceGroupsAsync(User));
    [HttpPost("resource-groups")]
    public async Task<IActionResult> SaveResourceGroup([FromBody] ApplicationResourceGroupDto request)
        => Success(await applications.SaveResourceGroupAsync(User, request));
    [HttpGet("resource-groups/{id}/impact")]
    public async Task<IActionResult> ResourceGroupImpact(string id)
        => Success(await applications.GetResourceGroupImpactAsync(User, id));
    [HttpGet("role-grants/{roleCode}")]
    public async Task<IActionResult> RoleGrants(string roleCode)
        => Success(await applications.GetRoleApplicationsAsync(User, roleCode));
    [HttpPost("role-grants/{roleCode}")]
    public async Task<IActionResult> SaveRoleGrants(string roleCode, [FromBody] List<RoleApplicationUpdate> request)
    {
        await applications.SaveRoleApplicationsAsync(User, roleCode, request);
        return Success(true);
    }
    [HttpGet("role-grants/{roleCode}/migration/{appCode}")]
    public async Task<IActionResult> RoleMigration(string roleCode, string appCode)
        => Success(await applications.GetRoleMigrationAsync(User, roleCode, appCode));
    [HttpPost("role-grants/{roleCode}/migration")]
    public async Task<IActionResult> MigrateRoleGrants(string roleCode, [FromBody] RoleApplicationMigrationRequest request)
        => Success(await applications.MigrateRoleApplicationsAsync(User, roleCode, request));

    private async Task<ApplicationAccessContext> MenuAccess(string appCode)
    {
        var actor = await applications.GetAccessAsync(User);
        if (!actor.PlatformAdministrator) throw new UnauthorizedAccessException("仅平台管理员可以跨应用管理菜单");
        if (appCode is not ("A" or "B")) throw new ArgumentException("无效应用");
        return new ApplicationAccessContext { UserId = actor.UserId, AppCode = appCode, PlatformAdministrator = true, AllResources = true };
    }
    [HttpGet("menu-admin/{appCode}")]
    public async Task<IActionResult> AdministrationMenus(string appCode, [FromServices] ISystemApplicationMenuService menuInstances,
        [FromServices] SqlSugar.SqlSugarScope scope, [FromServices] AutoMapper.IMapper mapper)
    {
        var access = await MenuAccess(appCode);
        if (appCode == "B") return Success(await menuInstances.GetTreeAsync(access, true));
        using var db = scope.GetConnection("calmadmin").CopyNew();
        var rows = await db.Queryable<Model.Menu.sys_menu>().OrderBy(x => x.Sort).ToListAsync();
        List<Model.Dto.FrontMenuDto> Build(string parent, HashSet<string> visited)
        {
            var result = new List<Model.Dto.FrontMenuDto>();
            foreach (var row in rows.Where(x => x.ParentId == parent))
            {
                if (!visited.Add(row.MenuId)) throw new InvalidOperationException("菜单存在循环父级");
                var dto = mapper.Map<Model.Dto.FrontMenuDto>(row); dto.meta.isEnable = row.Status == true;
                dto.children = Build(row.MenuId, visited); visited.Remove(row.MenuId); result.Add(dto);
            }
            return result;
        }
        return Success(Build("0", new HashSet<string>()));
    }
    [HttpPost("menu-admin/{appCode}/save")]
    public async Task<IActionResult> AdministrationSaveMenu(string appCode, [FromBody] Model.Dto.BackMenuDto request,
        [FromQuery] bool create, [FromServices] ISystemApplicationMenuService menuInstances, [FromServices] IMenuService menus)
    {
        var access = await MenuAccess(appCode);
        if (appCode == "B") await menuInstances.SaveMenuAsync(access, request);
        else if (!(create ? await menus.AddMenuAsync(request) : await menus.UpdateMenuAsync(request))) throw new InvalidOperationException("菜单保存失败");
        return Success(true);
    }
    [HttpPost("menu-admin/{appCode}/delete/{id}")]
    public async Task<IActionResult> AdministrationDeleteMenu(string appCode, string id,
        [FromServices] ISystemApplicationMenuService menuInstances, [FromServices] IMenuService menus)
    {
        var access = await MenuAccess(appCode);
        if (appCode == "B") { if (!int.TryParse(id, out var key)) throw new ArgumentException("菜单编号无效"); await menuInstances.DeleteMenuAsync(access, key); }
        else if (!await menus.DeleteMenuAsync(id)) throw new InvalidOperationException("菜单删除失败");
        return Success(true);
    }
    [HttpPost("menu-admin/{appCode}/button/{id}")]
    public async Task<IActionResult> AdministrationDeleteButton(string appCode, int id, [FromQuery] string authMark,
        [FromServices] ISystemApplicationMenuService menuInstances, [FromServices] SqlSugar.SqlSugarScope scope)
    {
        var access = await MenuAccess(appCode);
        if (appCode == "B") await menuInstances.DeleteButtonAsync(access, id, authMark);
        else
        {
            using var db = scope.GetConnection("calmadmin").CopyNew();
            var row = await db.Queryable<Model.Menu.sys_menu>().FirstAsync(x => x.MenuId == id.ToString()) ?? throw new ArgumentException("菜单不存在");
            var buttons = Newtonsoft.Json.JsonConvert.DeserializeObject<List<Model.Dto.FrontMenuAuthItemDto>>(row.MetaAuthList ?? "[]") ?? [];
            var json = Newtonsoft.Json.JsonConvert.SerializeObject(buttons.Where(x => x.authMark != authMark));
            await db.Updateable<Model.Menu.sys_menu>().SetColumns(x => x.MetaAuthList == json).Where(x => x.MenuId == row.MenuId).ExecuteCommandAsync();
        }
        return Success(true);
    }

    [HttpPost("menus/{appCode}")]
    public async Task<IActionResult> Menus(string appCode, [FromBody] List<string> menuIds)
    {
        await applications.SaveMenusAsync(User, appCode, menuIds);
        return Success(true);
    }

    [HttpPost("mcp-token")]
    public async Task<IActionResult> McpToken() => Success(new
    {
        token = await applications.CreateMcpTokenAsync(User),
        endpoint = "/mcp/v2"
    });
    [HttpPost("process-mcp-token")]
    public async Task<IActionResult> ProcessMcpToken()
    {
        var access = await applications.GetAccessAsync(User, true);
        var read = Service.ProcessBoardAccess.ForOperation(access, false, "process.read");
        var write = Service.ProcessBoardAccess.ForOperation(access, true, "process.write");
        var canRead = (read.HasPermission("ProcessBoard") || read.HasPermission("ProcessBoardConfig")) &&
            (read.McpScopes.Contains("*") || read.McpScopes.Contains("process.read"));
        var canWrite = write.HasPermission("ProcessBoardConfig") &&
            (write.McpScopes.Contains("*") || write.McpScopes.Contains("process.write"));
        if (!canRead && !canWrite) throw new UnauthorizedAccessException("请在当前系统的角色模板中配置工艺看板业务权限和 MCP 工具范围");
        return Success(new
        {
            token = await applications.CreateMcpTokenAsync(User),
            endpoint = "/mcp/process-board",
            expiresAtUtc = (await applications.GetSessionActivityAsync(User)).ExpiresAtUtc,
            scopes = new[] { canRead ? "process.read" : null, canWrite ? "process.write" : null }.OfType<string>().ToArray()
        });
    }

    private static IActionResult Success(object data) => new JsonResult(new { code = 200, msg = "操作成功", data });
}
