using System.Security.Claims;
using Model.SystemApplications;

namespace Interface;

public interface ISystemApplicationService
{
    Task RegisterSessionAsync(string userKey, string sessionId);
    Task<ApplicationAccessContext> GetAccessAsync(ClaimsPrincipal principal, bool requireApplication = false);
    /// <summary>已验证后台渠道按真实用户读取最新系统授权，不创建或冒用网页登录会话。</summary>
    Task<ApplicationAccessContext> GetChannelAccessAsync(string userId, string appCode);
    Task<List<SysApplicationEntity>> GetApplicationsAsync(ClaimsPrincipal principal);
    Task<object> CreateTicketAsync(ClaimsPrincipal principal, ApplicationTicketRequest request);
    Task<object> RedeemTicketAsync(ApplicationTicketRedeemRequest request);
    Task RevokeSessionAsync(ClaimsPrincipal principal);
    Task<SessionActivityResult> GetSessionActivityAsync(ClaimsPrincipal principal, int? idleMilliseconds = null);
    Task SaveApplicationAsync(ClaimsPrincipal principal, SysApplicationEntity application);
    Task<List<ApplicationGrantDto>> GetGrantsAsync(ClaimsPrincipal principal, string userId);
    Task<int> SaveGrantsAsync(ClaimsPrincipal principal, ApplicationGrantBatchDto request);
    Task<string> SaveAccountAsync(ClaimsPrincipal principal, UnifiedAccountSaveDto request);
    Task<object> GetGrantSourcesAsync(ClaimsPrincipal principal, string userId);
    Task<List<ApplicationTemplateDto>> GetTemplatesAsync(ClaimsPrincipal principal);
    Task<ApplicationTemplateDto> SaveTemplateAsync(ClaimsPrincipal principal, ApplicationTemplateDto request);
    Task<object> GetTemplateImpactAsync(ClaimsPrincipal principal, string templateId);
    Task<List<RoleApplicationUpdate>> GetRoleApplicationsAsync(ClaimsPrincipal principal, string roleCode);
    Task<List<ApplicationResourceGroupDto>> GetResourceGroupsAsync(ClaimsPrincipal principal);
    Task<ApplicationResourceGroupDto> SaveResourceGroupAsync(ClaimsPrincipal principal, ApplicationResourceGroupDto request);
    Task<object> GetResourceGroupImpactAsync(ClaimsPrincipal principal, string id);
    Task<object> GetResourceChoicesAsync(ClaimsPrincipal principal);
    Task<object> GetAuthorizationRevisionsAsync(ClaimsPrincipal principal, string kind, string id);
    Task SaveRoleApplicationsAsync(ClaimsPrincipal principal, string roleCode, List<RoleApplicationUpdate> request);
    Task<object> GetRoleMigrationAsync(ClaimsPrincipal principal, string roleCode, string appCode);
    Task<int> MigrateRoleApplicationsAsync(ClaimsPrincipal principal, string roleCode, RoleApplicationMigrationRequest request);
    Task SaveGrantAsync(ClaimsPrincipal principal, ApplicationGrantDto grant);
    Task<object> GetAdministrationAsync(ClaimsPrincipal principal);
    Task SaveMenusAsync(ClaimsPrincipal principal, string appCode, List<string> menuIds);
    Task<string> CreateMcpTokenAsync(ClaimsPrincipal principal);
    Task CleanupExpiredSessionsAsync(CancellationToken cancellationToken);
}
