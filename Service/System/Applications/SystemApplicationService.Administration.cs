using System.Security.Claims;
using System.Text.Json;
using Model.SystemApplications;
using Model.User;

namespace Service;

public sealed partial class SystemApplicationService
{
    public async Task<string> SaveAccountAsync(ClaimsPrincipal principal, UnifiedAccountSaveDto request)
    {
        using var operation = DatabaseOperationScope.Begin(_scope);
        await RequireAdministratorAsync(principal);
        var actorId = (await GetAccessAsync(principal)).UserId;
        var account = request.Account;
        account.userName = Require(account.userName, 128, "登录账号");
        if (request.Create)
        {
            account.userId = Guid.NewGuid().ToString("N");
            account.password = Require(account.password ?? "", 128, "初始密码");
        }
        else
        {
            account.userId = Require(account.userId ?? account.id ?? "", 64, "账号编码");
            var existing = await FindUserAsync(account.userId, allowDisabled: true);
            if (account.roleCodes == null && account.roles.Count == 0) account.roles = existing.RoleList;
        }
        if (account.userId == actorId && !account.enabled) throw new ArgumentException("不能停用当前管理账号");
        if (request.Grants != null && (request.Grants.Count > 2 || request.Grants.Select(x => x.AppCode).Distinct().Count() != request.Grants.Count))
            throw new ArgumentException("应用授权重复或超出范围");
        var tx = await Db.Ado.UseTranAsync(async () =>
        {
            var users = new UserInfoService(_scope);
            var saved = request.Create ? await users.AddUserAsync(account) : await users.UpdateUserAsync(account);
            if (!saved) throw new InvalidOperationException("账号保存失败");
            foreach (var grant in request.Grants ?? [])
            {
                if (grant.AppCode is not ("A" or "B")) throw new ArgumentException("无效应用");
                grant.UserId = account.userId;
                await SaveGrantCoreAsync(principal, grant, actorId);
            }
        });
        if (!tx.IsSuccess) throw tx.ErrorException ?? new InvalidOperationException("账号和授权保存失败");
        return account.userId;
    }

    public async Task<object> GetGrantSourcesAsync(ClaimsPrincipal principal, string userId)
    {
        using var operation = DatabaseOperationScope.Begin(_scope);
        await RequireAdministratorAsync(principal);
        var user = await FindUserAsync(userId, allowDisabled: true);
        var grants = await Db.Queryable<SysUserApplicationEntity>().Where(x => x.UserId == user.UserId).ToListAsync();
        var roles = await Db.Queryable<SysRole>().Where(x => x.enabled).ToListAsync();
        var inheritedRoles = roles.Where(x => user.RoleList.Contains(x.roleCode)).ToList();
        var cutovers = (await Db.Queryable<SysUserRoleApplicationCutoverEntity>()
            .Where(x => x.UserId == userId).Select(x => x.AppCode).ToListAsync()).ToHashSet();
        var processLines = Db.DbMaintenance.IsAnyTable("ProcessBoardConfig", false)
            ? (await Db.Queryable<Model.ProcessBoard.ProcessBoardConfigEntity>().Where(x => x.Kind == "Line")
                .Select(x => new { x.Id, x.Name }).ToListAsync()).ToDictionary(x => $"process:{x.Id}", x => x.Name)
            : new Dictionary<string, string>();
        var applications = new List<object>();
        foreach (var app in await Db.Queryable<SysApplicationEntity>().OrderBy(x => x.Sort).ToListAsync())
        {
            var direct = grants.FirstOrDefault(x => x.AppCode == app.AppCode);
            var bindings = RoleApplicationAccess.ForUser(await RoleApplicationAccess.LoadAsync(Db, app.AppCode), user);
            var roleManaged = direct == null || cutovers.Contains(app.AppCode);
            var effective = roleManaged
                ? RoleApplicationAccess.Combine(bindings, app.AppCode)
                : await EffectiveDirectGrantAsync(user, direct!);
            var processDescriptions = new List<string>();
            var rules = roleManaged
                ? bindings.Select(x => (Source: $"{x.RoleName} · {x.Name}", Grant: x.Grant)).ToList()
                : new List<(string Source, ApplicationGrantDto Grant)> { ("账号直接授权", effective!) };
            foreach (var rule in rules.Where(x => x.Grant?.Enabled == true))
            {
                var permissions = rule.Grant.Permissions.ToHashSet(StringComparer.OrdinalIgnoreCase);
                var canEdit = permissions.Contains("*") || permissions.Contains("ProcessBoardConfig");
                var canRead = canEdit || permissions.Contains("ProcessBoard");
                if (!canRead) continue;
                var names = rule.Grant.AllResources ? "全部工艺线体" :
                    string.Join("、", rule.Grant.LineCodes.Where(x => x.StartsWith("process:", StringComparison.OrdinalIgnoreCase))
                        .Select(x => processLines.GetValueOrDefault(x, x)));
                if (names.Length > 0)
                    processDescriptions.Add($"{names}：{(canEdit ? "查看、配置" : "查看")}（来源 {rule.Source}，字段受该授权的数据源范围限制）");
            }
            applications.Add(new
            {
                app.AppCode, Enabled = app.Enabled && user.Enabled && effective?.Enabled == true,
                UseLegacyPermissions = !roleManaged && direct!.UseLegacyPermissions,
                DirectPermissions = Parse(direct?.PermissionsJson),
                EffectivePermissions = effective?.Permissions ?? [],
                McpScopes = effective?.McpScopes ?? [], AllResources = effective?.AllResources ?? false,
                RoleManaged = roleManaged, HasDirectGrant = direct != null,
                ProcessDescriptions = processDescriptions,
                RoleTemplates = bindings.Select(x => new { x.RoleCode, x.RoleName, TemplateName = x.Name })
            });
        }
        return new
        {
            PlatformAdministrator = await Db.Queryable<SysPlatformAdministratorEntity>().AnyAsync(x => x.UserId == user.UserId),
            LegacyRoles = inheritedRoles.Select(x => new { x.roleCode, x.roleName, Permissions = x.permissionKeyList }),
            LegacyAccountPermissions = user.PermissionKeyList,
            Applications = applications
        };
    }

    public async Task<List<ApplicationTemplateDto>> GetTemplatesAsync(ClaimsPrincipal principal)
    {
        using var operation = DatabaseOperationScope.Begin(_scope);
        await RequireAdministratorAsync(principal);
        return (await Db.Queryable<SysApplicationGrantTemplateEntity>().OrderBy(x => x.Name).ToListAsync())
            .Select(x => new ApplicationTemplateDto { Id = x.Id, Name = x.Name, Version = x.Version,
                Grant = JsonSerializer.Deserialize<ApplicationGrantDto>(x.DefinitionJson)! }).ToList();
    }

    public async Task<ApplicationTemplateDto> SaveTemplateAsync(ClaimsPrincipal principal, ApplicationTemplateDto request)
    {
        using var operation = DatabaseOperationScope.Begin(_scope);
        await RequireAdministratorAsync(principal);
        request.Name = Require(request.Name, 128, "模板名称");
        var grant = request.Grant;
        if (grant.AppCode is not ("A" or "B" or "AB") || grant.AppCode != "A" && grant.UseLegacyPermissions)
            throw new ArgumentException("模板应用或旧角色兼容设置不合法");
        // Validate with the same encoding rules as account grants. Templates contain no account binding.
        Encode(grant.Permissions); Encode(grant.McpScopes); Encode(grant.LineCodes);
        Encode(grant.ProjectCodes); Encode(grant.DeviceCodes); EncodeSources(grant.SourceKeys);
        grant.SourceKeys = Parse(EncodeSources(grant.SourceKeys), StringComparer.Ordinal).ToList();
        grant.UserId = "";
        var create = string.IsNullOrWhiteSpace(request.Id);
        var actorId = (await GetAccessAsync(principal)).UserId;
        var row = new SysApplicationGrantTemplateEntity
        {
            Id = create ? Guid.NewGuid().ToString("N") : request.Id,
            Name = request.Name, AppCode = grant.AppCode, DefinitionJson = JsonSerializer.Serialize(grant),
            Version = create ? 1 : request.Version + 1, UpdatedAtUtc = DateTime.UtcNow
        };
        if (create) await WithAuthorizationTransactionAsync(async () =>
        {
            await Db.Insertable(row).ExecuteCommandAsync();
            await AuthorizationRevisions.CaptureAsync(Db, row, actorId);
        });
        else
        {
            await WithAuthorizationTransactionAsync(async () =>
            {
                var previous = await Db.Queryable<SysApplicationGrantTemplateEntity>().InSingleAsync(row.Id)
                    ?? throw new ArgumentException("模板不存在");
                await AuthorizationRevisions.CaptureAsync(Db, previous, actorId);
                var links = await Db.Queryable<SysRoleApplicationEntity>().Where(x => x.TemplateId == row.Id).ToListAsync();
                if (links.Count > 0 && !request.ConfirmPublish)
                    throw new ArgumentException("该模板已用于角色授权，请先预览影响并确认发布");
                if (links.Any(x => row.AppCode != "AB" && row.AppCode != x.AppCode) ||
                    links.Count > 0 && grant.UseLegacyPermissions)
                    throw new ArgumentException("模板仍被角色引用，不能改为不兼容的适用系统或启用旧权限继承");
                if (await Db.Updateable(row).Where(x => x.Id == row.Id && x.Version == request.Version).ExecuteCommandAsync() != 1)
                    throw new InvalidOperationException("模板已修改，请刷新后重试");
                await AuthorizationRevisions.CaptureAsync(Db, row, actorId);
            });
        }
        request.Id = row.Id; request.Version = row.Version;
        return request;
    }
}
