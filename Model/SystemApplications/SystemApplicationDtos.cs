namespace Model.SystemApplications;

public sealed class SessionActivityRequest
{
    public int IdleMilliseconds { get; set; }
}

public sealed class SessionActivityResult
{
    public string SessionId { get; init; } = string.Empty;
    // 使用 ISO UTC 字符串，避免全局日期格式丢失时区。
    public string ServerTimeUtc { get; init; } = string.Empty;
    public string ExpiresAtUtc { get; init; } = string.Empty;
    public int IdleTimeoutSeconds { get; init; } = 20 * 60;
    public string? Token { get; init; }
    public string? PortalToken { get; init; }
}

public sealed class ApplicationGrantDto
{
    [System.Text.Json.Serialization.JsonIgnore, Newtonsoft.Json.JsonIgnore]
    public List<ApplicationGrantDto>? GrantRules { get; set; }
    public string UserId { get; set; } = string.Empty;
    public string AppCode { get; set; } = string.Empty;
    public bool Enabled { get; set; } = true;
    public bool UseLegacyPermissions { get; set; }
    public bool AllResources { get; set; }
    public List<string> Permissions { get; set; } = [];
    public List<string> McpScopes { get; set; } = [];
    public List<string> LineCodes { get; set; } = [];
    public List<string> ProjectCodes { get; set; } = [];
    public List<string> DeviceCodes { get; set; } = [];
    public List<string> SourceKeys { get; set; } = [];
}

public sealed class ApplicationTicketRequest
{
    public string AppCode { get; set; } = string.Empty;
    public string CodeChallenge { get; set; } = string.Empty;
    public string State { get; set; } = string.Empty;
}

public sealed class ApplicationTicketRedeemRequest
{
    public string AppCode { get; set; } = string.Empty;
    public string Ticket { get; set; } = string.Empty;
    public string CodeVerifier { get; set; } = string.Empty;
    public string State { get; set; } = string.Empty;
}

public sealed class ApplicationAccessContext
{
    [System.Text.Json.Serialization.JsonIgnore, Newtonsoft.Json.JsonIgnore]
    public IReadOnlyList<ApplicationGrantDto>? GrantRules { get; init; }
    public string UserId { get; init; } = string.Empty;
    public string UserName { get; init; } = string.Empty;
    public string SessionId { get; init; } = string.Empty;
    public string AppCode { get; init; } = string.Empty;
    public bool PlatformAdministrator { get; init; }
    public bool AllResources { get; init; }
    public HashSet<string> Permissions { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> McpScopes { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> LineCodes { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> ProjectCodes { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> DeviceCodes { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> SourceKeys { get; init; } = new(StringComparer.Ordinal);
    public bool HasPermission(string key) => Permissions.Contains("*") || Permissions.Contains(key);
}

public sealed class ApplicationGrantBatchDto
{
    public List<string> UserIds { get; set; } = [];
    public string Mode { get; set; } = "Append";
    public ApplicationGrantDto Grant { get; set; } = new();
    public bool? Enabled { get; set; }
    public bool? UseLegacyPermissions { get; set; }
    public bool? AllResources { get; set; }
    public bool Confirm { get; set; }
}

public sealed class UnifiedAccountSaveDto
{
    public Model.User.AccountSaveDto Account { get; set; } = new();
    public bool Create { get; set; }
    // null preserves application grants; only explicitly submitted apps are changed.
    public List<ApplicationGrantDto>? Grants { get; set; }
}
public sealed class ApplicationTemplateDto
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public int Version { get; set; }
    public ApplicationGrantDto Grant { get; set; } = new();
    public bool ConfirmPublish { get; set; }
}

public sealed class RoleApplicationUpdate
{
    public string AppCode { get; set; } = "";
    public string TemplateId { get; set; } = "";
    public ApplicationResourceScope? Scope { get; set; }
    public string? ResourceGroupId { get; set; }
}

public sealed class ApplicationResourceScope
{
    public bool AllResources { get; set; }
    public List<string> LineCodes { get; set; } = [];
    public List<string> ProjectCodes { get; set; } = [];
    public List<string> DeviceCodes { get; set; } = [];
    public List<string> SourceKeys { get; set; } = [];
}

public sealed class ApplicationResourceGroupDto
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string AppCode { get; set; } = "AB";
    public int Version { get; set; }
    public bool ConfirmPublish { get; set; }
    public ApplicationResourceScope Scope { get; set; } = new();
}

public sealed class RoleApplicationMigrationRequest
{
    public string AppCode { get; set; } = "";
    public List<string> UserIds { get; set; } = [];
}
