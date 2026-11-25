using System.Data;
using System.Security.Claims;
using System.Text.Json;
using Model.SystemApplications;
using Model.User;

namespace Service;

public sealed partial class SystemApplicationService
{
    public async Task<List<RoleApplicationUpdate>> GetRoleApplicationsAsync(ClaimsPrincipal principal, string roleCode)
    {
        using var operation = DatabaseOperationScope.Begin(_scope);
        await RequireAdministratorAsync(principal);
        return (await Db.Queryable<SysRoleApplicationEntity>().Where(x => x.RoleCode == roleCode).ToListAsync())
            .Select(x => new RoleApplicationUpdate
            {
                AppCode = x.AppCode, TemplateId = x.TemplateId, ResourceGroupId = x.ResourceGroupId,
                Scope = x.ScopeJson == null ? null : JsonSerializer.Deserialize<ApplicationResourceScope>(x.ScopeJson)
            }).ToList();
    }

    public async Task SaveRoleApplicationsAsync(ClaimsPrincipal principal, string roleCode, List<RoleApplicationUpdate> request)
    {
        using var operation = DatabaseOperationScope.Begin(_scope);
        await RequireAdministratorAsync(principal);
        if (request.Count != 2 || !request.Select(x => x.AppCode).ToHashSet().SetEquals(["A", "B"]))
            throw new ArgumentException("请分别提交 A 和 B 的授权");

        await WithAuthorizationTransactionAsync(async () =>
        {
            var role = await Db.Queryable<SysRole>().FirstAsync(x => x.roleCode == roleCode)
                ?? throw new ArgumentException("角色不存在");
            foreach (var item in request.Where(x => x.TemplateId != ""))
            {
                if (item.Scope != null && !string.IsNullOrWhiteSpace(item.ResourceGroupId))
                    throw new ArgumentException("自定义资源范围和资源组只能选择一种");
                if (item.Scope != null) item.Scope = NormalizeResourceScope(item.Scope);
                if (!string.IsNullOrWhiteSpace(item.ResourceGroupId))
                {
                    var group = await Db.Queryable<SysApplicationResourceGroupEntity>().InSingleAsync(item.ResourceGroupId);
                    if (group == null || group.AppCode != "AB" && group.AppCode != item.AppCode)
                        throw new ArgumentException("资源组不存在或不适用于当前系统");
                }
                var template = await Db.Queryable<SysApplicationGrantTemplateEntity>().InSingleAsync(item.TemplateId);
                var grant = template == null ? null : JsonSerializer.Deserialize<ApplicationGrantDto>(template.DefinitionJson);
                if (template == null || (template.AppCode != item.AppCode && template.AppCode != "AB") ||
                    grant is not { Enabled: true, UseLegacyPermissions: false })
                    throw new ArgumentException($"请选择适用于 {item.AppCode} 的模板，且模板须启用并且未启用旧权限继承");
            }
            await Db.Deleteable<SysRoleApplicationEntity>().Where(x => x.RoleCode == role.roleCode).ExecuteCommandAsync();
            foreach (var item in request.Where(x => x.TemplateId != ""))
                await Db.Insertable(new SysRoleApplicationEntity
                {
                    RoleCode = role.roleCode, AppCode = item.AppCode, TemplateId = item.TemplateId,
                    ScopeJson = item.Scope == null ? null : JsonSerializer.Serialize(item.Scope),
                    ResourceGroupId = string.IsNullOrWhiteSpace(item.ResourceGroupId) ? null : item.ResourceGroupId
                }).ExecuteCommandAsync();
        });
    }

    public async Task<object> GetTemplateImpactAsync(ClaimsPrincipal principal, string templateId)
    {
        using var operation = DatabaseOperationScope.Begin(_scope);
        await RequireAdministratorAsync(principal);
        var links = await Db.Queryable<SysRoleApplicationEntity>().Where(x => x.TemplateId == templateId).ToListAsync();
        return await DescribeAuthorizationImpactAsync(links);
    }

    private async Task<object> DescribeAuthorizationImpactAsync(List<SysRoleApplicationEntity> links)
    {
        var enabledRoles = (await Db.Queryable<SysRole>().Where(x => x.enabled).Select(x => x.roleCode)
            .ToListAsync()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var enabledApps = (await Db.Queryable<SysApplicationEntity>().Where(x => x.Enabled).Select(x => x.AppCode)
            .ToListAsync()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var direct = (await Db.Queryable<SysUserApplicationEntity>().Select(x => new { x.UserId, x.AppCode })
            .ToListAsync()).Select(x => (x.UserId, x.AppCode)).ToHashSet();
        var cutovers = (await Db.Queryable<SysUserRoleApplicationCutoverEntity>().ToListAsync())
            .Select(x => (x.UserId, x.AppCode)).ToHashSet();
        var users = await Db.Queryable<SysUserInfo>().Where(x => x.Enabled)
            .Select(x => new SysUserInfo { UserId = x.UserId, Roles = x.Roles }).ToListAsync();
        return new
        {
            Links = links,
            AccountCount = users.Count(user => links.Any(link =>
                enabledRoles.Contains(link.RoleCode) && enabledApps.Contains(link.AppCode) &&
                user.RoleList.Contains(link.RoleCode, StringComparer.OrdinalIgnoreCase) &&
                (!direct.Contains((user.UserId, link.AppCode)) || cutovers.Contains((user.UserId, link.AppCode)))))
        };
    }

    private sealed record MigrationPreview(string UserId, string Name, bool CanSwitch, List<string> Differences);

    private async Task<List<MigrationPreview>> PreviewRoleMigrationAsync(string roleCode, string appCode, string[]? selectedIds)
    {
        var bindings = await RoleApplicationAccess.LoadAsync(Db, appCode);
        if (!bindings.Any(x => x.RoleCode.Equals(roleCode, StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("请先为当前角色配置此系统的有效授权模板");
        var oldGrants = await Db.Queryable<SysUserApplicationEntity>().Where(x => x.AppCode == appCode)
            .WhereIF(selectedIds != null, x => selectedIds!.Contains(x.UserId)).ToListAsync();
        var cutovers = (await Db.Queryable<SysUserRoleApplicationCutoverEntity>().Where(x => x.AppCode == appCode)
            .Select(x => x.UserId).ToListAsync()).ToHashSet();
        var administrators = (await Db.Queryable<SysPlatformAdministratorEntity>().Select(x => x.UserId)
            .ToListAsync()).ToHashSet();
        var users = (await Db.Queryable<SysUserInfo>().Where(x => x.Enabled)
            .WhereIF(selectedIds != null, x => selectedIds!.Contains(x.UserId)).ToListAsync())
            .Where(x => x.RoleList.Contains(roleCode, StringComparer.OrdinalIgnoreCase)).ToDictionary(x => x.UserId);
        var result = new List<MigrationPreview>();
        foreach (var row in oldGrants.Where(x => users.ContainsKey(x.UserId) && !cutovers.Contains(x.UserId)))
        {
            var user = users[row.UserId];
            var candidate = RoleApplicationAccess.Combine(RoleApplicationAccess.ForUser(bindings, user), appCode)!;
            var old = await EffectiveDirectGrantAsync(user, row);
            var differences = new List<string>();
            if (!old.Enabled) differences.Add("原账号授权禁止进入，切换将开通系统");
            if (appCode == "A" && administrators.Contains(user.UserId)) differences.Add("平台管理员保留 A 的直接授权");
            if (old.AllResources != candidate.AllResources) differences.Add("全部资源授权不同");
            Compare("业务权限", old.Permissions, candidate.Permissions);
            Compare("MCP 工具", old.McpScopes, candidate.McpScopes);
            if (!old.AllResources || !candidate.AllResources)
            {
                Compare("线体", old.LineCodes, candidate.LineCodes);
                Compare("项目", old.ProjectCodes, candidate.ProjectCodes);
                Compare("设备", old.DeviceCodes, candidate.DeviceCodes);
                Compare("数据源", old.SourceKeys, candidate.SourceKeys, StringComparer.Ordinal);
            }
            foreach (var (action, write, scope) in new[]
            {
                ("工艺看板查看", false, (string?)null),
                ("工艺看板配置", true, (string?)null),
                ("工艺 MCP 读取", false, (string?)"process.read"),
                ("工艺 MCP 配置", true, (string?)"process.write")
            })
            {
                var oldScope = ProcessBoardAccess.ForOperation(MigrationContext(old), write, scope);
                var nextScope = ProcessBoardAccess.ForOperation(MigrationContext(candidate), write, scope);
                Compare(action + "线体", OperationLines(oldScope, write, scope), OperationLines(nextScope, write, scope));
                Compare(action + "数据源", OperationSources(oldScope, write, scope), OperationSources(nextScope, write, scope), StringComparer.Ordinal);
            }
            result.Add(new MigrationPreview(user.UserId,
                string.IsNullOrWhiteSpace(user.NickName) ? user.UserName : user.NickName, differences.Count == 0, differences));

            void Compare(string label, List<string> before, List<string> after, StringComparer? comparer = null)
            {
                comparer ??= StringComparer.OrdinalIgnoreCase;
                var removed = before.Except(after, comparer).ToArray();
                var added = after.Except(before, comparer).ToArray();
                if (removed.Length > 0) differences.Add($"{label}减少：{string.Join("、", removed)}");
                if (added.Length > 0) differences.Add($"{label}增加：{string.Join("、", added)}");
            }
        }
        return result;
    }

    public async Task<object> GetRoleMigrationAsync(ClaimsPrincipal principal, string roleCode, string appCode)
    {
        using var operation = DatabaseOperationScope.Begin(_scope);
        await RequireAdministratorAsync(principal);
        ValidateMigrationApp(appCode);
        return await PreviewRoleMigrationAsync(roleCode, appCode, null);
    }

    public async Task<int> MigrateRoleApplicationsAsync(ClaimsPrincipal principal, string roleCode, RoleApplicationMigrationRequest request)
    {
        using var operation = DatabaseOperationScope.Begin(_scope);
        await RequireAdministratorAsync(principal);
        ValidateMigrationApp(request.AppCode);
        var ids = request.UserIds.Select(x => Require(x, 64, "账号编码")).Distinct().ToArray();
        if (ids.Length is < 1 or > 100) throw new ArgumentException("每次请选择 1 到 100 个账号");
        await WithAuthorizationTransactionAsync(async () =>
        {
            var preview = await PreviewRoleMigrationAsync(roleCode, request.AppCode, ids);
            if (preview.Count != ids.Length || preview.Any(x => !x.CanSwitch))
                throw new InvalidOperationException("部分账号已迁移或权限存在差异，请重新预览");
            await Db.Insertable(ids.Select(x => new SysUserRoleApplicationCutoverEntity
            {
                UserId = x, AppCode = request.AppCode
            }).ToList()).ExecuteCommandAsync();
        });
        return ids.Length;
    }

    private static void ValidateMigrationApp(string appCode)
    {
        if (appCode is not ("A" or "B")) throw new ArgumentException("无效系统");
    }

    private static ApplicationAccessContext MigrationContext(ApplicationGrantDto grant) => new()
    {
        GrantRules = grant.GrantRules, AllResources = grant.AllResources,
        Permissions = new(grant.Permissions, StringComparer.OrdinalIgnoreCase),
        McpScopes = new(grant.McpScopes, StringComparer.OrdinalIgnoreCase),
        LineCodes = new(grant.LineCodes, StringComparer.OrdinalIgnoreCase),
        SourceKeys = new(grant.SourceKeys, StringComparer.Ordinal)
    };

    private static bool HasProcessOperation(ApplicationAccessContext access, bool write, string? scope) =>
        (write ? access.HasPermission("ProcessBoardConfig") :
            access.HasPermission("ProcessBoard") || access.HasPermission("ProcessBoardConfig")) &&
        (scope == null || access.McpScopes.Contains("*") || access.McpScopes.Contains(scope));

    private static List<string> OperationLines(ApplicationAccessContext access, bool write, string? scope) =>
        !HasProcessOperation(access, write, scope) ? [] : access.AllResources ? ["全部工艺线体"] :
            access.LineCodes.Where(x => x.StartsWith("process:", StringComparison.OrdinalIgnoreCase)).ToList();

    private static List<string> OperationSources(ApplicationAccessContext access, bool write, string? scope) =>
        !HasProcessOperation(access, write, scope) ? [] : access.AllResources ? ["全部工艺数据源"] : access.SourceKeys.ToList();

    private async Task WithAuthorizationTransactionAsync(Func<Task> action)
    {
        var ado = Db.Ado;
        ado.BeginTran(IsolationLevel.Serializable);
        try
        {
            await action();
            await ado.CommitTranAsync();
        }
        catch
        {
            await ado.RollbackTranAsync();
            throw;
        }
    }
}
