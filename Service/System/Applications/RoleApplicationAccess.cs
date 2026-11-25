using System.Text.Json;
using Model.SystemApplications;
using Model.User;
using SqlSugar;

namespace Service;

internal static class RoleApplicationAccess
{
    internal sealed record Binding(string RoleCode, string RoleName, string TemplateId, string Name, ApplicationGrantDto Grant);

    internal static async Task<List<Binding>> LoadAsync(ISqlSugarClient db, string appCode)
    {
        var rows = await db.Queryable<SysRoleApplicationEntity, SysRole, SysApplicationGrantTemplateEntity, SysApplicationResourceGroupEntity>(
                (link, role, template, group) => new JoinQueryInfos(
                    JoinType.Inner, link.RoleCode == role.roleCode && role.enabled,
                    JoinType.Inner, link.TemplateId == template.Id,
                    JoinType.Left, link.ResourceGroupId == group.Id))
            .Where((link, role, template, group) => link.AppCode == appCode &&
                (template.AppCode == appCode || template.AppCode == "AB"))
            .Select((link, role, template, group) => new
            {
                link.RoleCode, RoleName = role.roleName, link.TemplateId, template.Name, template.DefinitionJson,
                link.ScopeJson, link.ResourceGroupId, GroupAppCode = group.AppCode, GroupScopeJson = group.ScopeJson
            })
            .ToListAsync();
        var result = new List<Binding>();
        foreach (var row in rows)
        {
            var grant = JsonSerializer.Deserialize<ApplicationGrantDto>(row.DefinitionJson);
            if (grant is not { Enabled: true, UseLegacyPermissions: false }) continue;
            var scopeJson = row.ScopeJson;
            if (!string.IsNullOrWhiteSpace(row.ResourceGroupId))
            {
                if (row.GroupAppCode != appCode && row.GroupAppCode != "AB") continue;
                scopeJson = row.GroupScopeJson;
            }
            if (scopeJson != null)
            {
                var resourceScope = JsonSerializer.Deserialize<ApplicationResourceScope>(scopeJson)
                    ?? throw new InvalidOperationException("角色资源范围无法读取");
                grant.AllResources = resourceScope.AllResources;
                grant.LineCodes = resourceScope.LineCodes;
                grant.ProjectCodes = resourceScope.ProjectCodes;
                grant.DeviceCodes = resourceScope.DeviceCodes;
                grant.SourceKeys = resourceScope.SourceKeys;
            }
            grant.AppCode = appCode;
            grant.SourceKeys = grant.SourceKeys.Select(x => x.Replace('|', '\u001f')).ToList();
            result.Add(new Binding(row.RoleCode, row.RoleName, row.TemplateId, row.Name, grant));
        }
        return result;
    }

    internal static List<Binding> ForUser(IEnumerable<Binding> bindings, SysUserInfo user)
    {
        var roles = user.RoleList.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return bindings.Where(x => roles.Contains(x.RoleCode)).ToList();
    }

    internal static ApplicationGrantDto? Combine(List<Binding> bindings, string appCode)
    {
        if (bindings.Count == 0) return null;
        var grants = bindings.Select(x => x.Grant).ToList();
        var bounded = grants.Where(x => !x.AllResources).ToList();
        // Existing consumers read one resource context. Use only shared ranges when roles disagree
        // so an action from one template cannot acquire resources from another.
        List<string> Shared(Func<ApplicationGrantDto, List<string>> field, StringComparer comparer)
        {
            if (bounded.Count == 0) return [];
            var values = field(bounded[0]).ToHashSet(comparer);
            foreach (var grant in bounded.Skip(1)) values.IntersectWith(field(grant));
            return values.ToList();
        }
        return new ApplicationGrantDto
        {
            GrantRules = grants,
            AppCode = appCode,
            AllResources = bounded.Count == 0,
            Permissions = grants.SelectMany(x => x.Permissions).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            McpScopes = grants.SelectMany(x => x.McpScopes).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            LineCodes = Shared(x => x.LineCodes, StringComparer.OrdinalIgnoreCase),
            ProjectCodes = Shared(x => x.ProjectCodes, StringComparer.OrdinalIgnoreCase),
            DeviceCodes = Shared(x => x.DeviceCodes, StringComparer.OrdinalIgnoreCase),
            SourceKeys = Shared(x => x.SourceKeys, StringComparer.Ordinal)
        };
    }

    internal static async Task<bool> IsAdmittedAsync(ISqlSugarClient db, string userId, string appCode)
    {
        if (!await db.Queryable<SysApplicationEntity>().AnyAsync(x => x.AppCode == appCode && x.Enabled)) return false;
        var user = await db.Queryable<SysUserInfo>().FirstAsync(x => x.UserId == userId && x.Enabled);
        if (user == null) return false;
        var direct = await db.Queryable<SysUserApplicationEntity>()
            .FirstAsync(x => x.UserId == userId && x.AppCode == appCode);
        if (direct != null && !await db.Queryable<SysUserRoleApplicationCutoverEntity>()
                .AnyAsync(x => x.UserId == userId && x.AppCode == appCode))
            return direct.Enabled;
        return ForUser(await LoadAsync(db, appCode), user).Count != 0;
    }

    internal static async Task<List<string>> AdmittedUsersAsync(ISqlSugarClient db, string appCode, List<SysUserInfo>? candidates = null)
    {
        if (!await db.Queryable<SysApplicationEntity>().AnyAsync(x => x.AppCode == appCode && x.Enabled)) return [];
        var bindings = await LoadAsync(db, appCode);
        var ids = candidates?.Select(x => x.UserId).ToArray();
        var cutovers = (await db.Queryable<SysUserRoleApplicationCutoverEntity>().Where(x => x.AppCode == appCode)
            .WhereIF(ids != null, x => ids!.Contains(x.UserId))
            .Select(x => x.UserId).ToListAsync()).ToHashSet();
        var direct = (await db.Queryable<SysUserApplicationEntity>().Where(x => x.AppCode == appCode)
            .WhereIF(ids != null, x => ids!.Contains(x.UserId)).ToListAsync())
            .ToDictionary(x => x.UserId);
        var users = candidates ?? await db.Queryable<SysUserInfo>().Where(x => x.Enabled)
            .Select(x => new SysUserInfo { UserId = x.UserId, Roles = x.Roles }).ToListAsync();
        return users.Where(user => (candidates == null || user.Enabled) &&
            (direct.TryGetValue(user.UserId, out var grant) && !cutovers.Contains(user.UserId)
                ? grant.Enabled : ForUser(bindings, user).Count != 0)).Select(x => x.UserId).ToList();
    }
}
