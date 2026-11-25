using Model.ProcessBoard;
using Model.SystemApplications;

namespace Service;

/// <summary>Preserves each role's operation and resource scope throughout a process-board operation.</summary>
public static class ProcessBoardAccess
{
    public static ApplicationAccessContext ForOperation(ApplicationAccessContext access, bool write = false, string? mcpScope = null)
    {
        if (access.GrantRules == null) return access;
        var rules = access.GrantRules.Where(rule =>
            (rule.Permissions.Contains("*") || rule.Permissions.Contains("ProcessBoardConfig", StringComparer.OrdinalIgnoreCase) ||
             !write && rule.Permissions.Contains("ProcessBoard", StringComparer.OrdinalIgnoreCase)) &&
            (mcpScope == null || rule.McpScopes.Contains("*") || rule.McpScopes.Contains(mcpScope, StringComparer.OrdinalIgnoreCase)))
            .ToList();
        return Project(access, rules);
    }

    public static ApplicationAccessContext ForLine(ApplicationAccessContext access, long lineId)
    {
        if (access.GrantRules == null) return access;
        return Project(access, access.GrantRules.Where(rule => rule.AllResources ||
            lineId > 0 && rule.LineCodes.Contains($"process:{lineId}", StringComparer.OrdinalIgnoreCase)).ToList());
    }

    public static void RequireField(ApplicationAccessContext access, ProcessFieldDefinition field)
    {
        if (access.GrantRules == null)
        {
            if (field.FixedText == null) ProcessBoardService.RequireSource(access, field.Source);
            foreach (var source in field.Variables.Values) ProcessBoardService.RequireSource(access, source);
            return;
        }
        var sources = field.Variables.Values.AsEnumerable();
        if (field.FixedText == null) sources = sources.Append(field.Source);
        if (!sources.All(source => IsSourceAllowed(access, source)))
            throw new UnauthorizedAccessException("当前线体与字段数据源没有匹配的操作授权");
    }

    public static ApplicationAccessContext ForDefinition(ApplicationAccessContext access, ProcessBoardDefinition definition)
    {
        access = ForOperation(access, write: true);
        var lineId = definition.Kind == "Card" ? definition.ParentId : definition.Kind == "Line" ? definition.Id : 0;
        access = ForLine(access, lineId);
        if (access.GrantRules == null) return access;
        var sources = definition.Devices.Concat(definition.Fields.SelectMany(field =>
            field.FixedText == null ? field.Variables.Values.Append(field.Source) : field.Variables.Values)).ToList();
        if (access.GrantRules.Count == 0 || !sources.All(source => IsSourceAllowed(access, source)))
            throw new UnauthorizedAccessException("没有同时覆盖此工艺线体及数据源的配置授权");
        return access;
    }

    private static bool IsSourceAllowed(ApplicationAccessContext lineAccess, ProcessSourceBinding source) =>
        source.FixedValue.HasValue || lineAccess.GrantRules!.Any(rule => rule.AllResources ||
            rule.SourceKeys.Contains(source.TenantMark + "\u001f" + source.DeviceMark, StringComparer.Ordinal));

    private static ApplicationAccessContext Project(ApplicationAccessContext access, List<ApplicationGrantDto> rules)
    {
        return new ApplicationAccessContext
        {
            UserId = access.UserId, UserName = access.UserName, SessionId = access.SessionId, AppCode = access.AppCode,
            PlatformAdministrator = access.PlatformAdministrator, GrantRules = rules,
            AllResources = rules.Any(x => x.AllResources),
            Permissions = new(rules.SelectMany(x => x.Permissions), StringComparer.OrdinalIgnoreCase),
            McpScopes = new(rules.SelectMany(x => x.McpScopes), StringComparer.OrdinalIgnoreCase),
            LineCodes = new(rules.SelectMany(x => x.LineCodes), StringComparer.OrdinalIgnoreCase),
            ProjectCodes = new(rules.SelectMany(x => x.ProjectCodes), StringComparer.OrdinalIgnoreCase),
            DeviceCodes = new(rules.SelectMany(x => x.DeviceCodes), StringComparer.OrdinalIgnoreCase),
            SourceKeys = new(rules.SelectMany(x => x.SourceKeys), StringComparer.Ordinal)
        };
    }
}
