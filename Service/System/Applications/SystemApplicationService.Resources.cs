using System.Security.Claims;
using System.Text.Json;
using Model.EdgeGateway;
using Model.ProcessBoard;
using Model.ProjectManage;
using Model.SystemApplications;

namespace Service;

public sealed partial class SystemApplicationService
{
    private static ApplicationResourceScope NormalizeResourceScope(ApplicationResourceScope value)
    {
        if (value == null || value.LineCodes == null || value.ProjectCodes == null ||
            value.DeviceCodes == null || value.SourceKeys == null)
            throw new ArgumentException("请提交完整的资源范围，未选择的类别使用空列表");
        return new ApplicationResourceScope
        {
            AllResources = value.AllResources,
            LineCodes = Parse(Encode(value.LineCodes)).ToList(),
            ProjectCodes = Parse(Encode(value.ProjectCodes)).ToList(),
            DeviceCodes = Parse(Encode(value.DeviceCodes)).ToList(),
            SourceKeys = Parse(EncodeSources(value.SourceKeys), StringComparer.Ordinal).ToList()
        };
    }

    public async Task<List<ApplicationResourceGroupDto>> GetResourceGroupsAsync(ClaimsPrincipal principal)
    {
        using var operation = DatabaseOperationScope.Begin(_scope);
        await RequireAdministratorAsync(principal);
        return (await Db.Queryable<SysApplicationResourceGroupEntity>().OrderBy(x => x.Name).ToListAsync())
            .Select(x => new ApplicationResourceGroupDto
            {
                Id = x.Id, Name = x.Name, AppCode = x.AppCode, Version = x.Version,
                Scope = JsonSerializer.Deserialize<ApplicationResourceScope>(x.ScopeJson)!
            }).ToList();
    }

    public async Task<object> GetResourceGroupImpactAsync(ClaimsPrincipal principal, string id)
    {
        using var operation = DatabaseOperationScope.Begin(_scope);
        await RequireAdministratorAsync(principal);
        var links = await Db.Queryable<SysRoleApplicationEntity>().Where(x => x.ResourceGroupId == id).ToListAsync();
        return await DescribeAuthorizationImpactAsync(links);
    }

    public async Task<ApplicationResourceGroupDto> SaveResourceGroupAsync(ClaimsPrincipal principal, ApplicationResourceGroupDto request)
    {
        using var operation = DatabaseOperationScope.Begin(_scope);
        await RequireAdministratorAsync(principal);
        request.Name = Require(request.Name, 128, "资源组名称");
        if (request.AppCode is not ("A" or "B" or "AB")) throw new ArgumentException("无效系统");
        request.Scope = NormalizeResourceScope(request.Scope);
        var create = string.IsNullOrWhiteSpace(request.Id);
        var actorId = (await GetAccessAsync(principal)).UserId;
        var row = new SysApplicationResourceGroupEntity
        {
            Id = create ? Guid.NewGuid().ToString("N") : Require(request.Id, 64, "资源组编号"),
            Name = request.Name, AppCode = request.AppCode, ScopeJson = JsonSerializer.Serialize(request.Scope),
            Version = create ? 1 : request.Version + 1
        };
        await WithAuthorizationTransactionAsync(async () =>
        {
            if (!create)
            {
                var previous = await Db.Queryable<SysApplicationResourceGroupEntity>().InSingleAsync(row.Id)
                    ?? throw new ArgumentException("资源组不存在");
                await AuthorizationRevisions.CaptureAsync(Db, previous, actorId);
            }
            var links = await Db.Queryable<SysRoleApplicationEntity>().Where(x => x.ResourceGroupId == row.Id).ToListAsync();
            if (links.Count > 0 && !request.ConfirmPublish)
                throw new ArgumentException("请先预览资源组关联角色并确认发布");
            if (links.Any(x => row.AppCode != "AB" && x.AppCode != row.AppCode))
                throw new ArgumentException("资源组仍被其他系统的角色引用，不能改变适用系统");
            if (create) await Db.Insertable(row).ExecuteCommandAsync();
            else if (await Db.Updateable(row).Where(x => x.Id == row.Id && x.Version == request.Version)
                    .ExecuteCommandAsync() != 1)
                throw new InvalidOperationException("资源组已修改，请刷新后重试");
            await AuthorizationRevisions.CaptureAsync(Db, row, actorId);
        });
        request.Id = row.Id;
        request.Version = row.Version;
        return request;
    }

    public async Task<object> GetAuthorizationRevisionsAsync(ClaimsPrincipal principal, string kind, string id)
    {
        using var operation = DatabaseOperationScope.Begin(_scope);
        await RequireAdministratorAsync(principal);
        if (kind is not ("template" or "resource-group")) throw new ArgumentException("无效授权类型");
        return await Db.Queryable<SysApplicationAuthorizationRevisionEntity>()
            .Where(x => x.Kind == kind && x.EntityId == id).OrderByDescending(x => x.Version)
            .Select(x => new { x.Version, x.ActorId, x.RecordedAtUtc, x.DefinitionJson }).ToListAsync();
    }

    private sealed record ResourceChoice(string Value, string Label, string Description);

    public async Task<object> GetResourceChoicesAsync(ClaimsPrincipal principal)
    {
        using var operation = DatabaseOperationScope.Begin(_scope);
        await RequireAdministratorAsync(principal);
        var lines = new List<ResourceChoice>();
        var projects = new List<ResourceChoice>();
        var devices = new List<ResourceChoice>();
        var sources = new List<ResourceChoice>();
        if (Db.DbMaintenance.IsAnyTable("ProcessBoardConfig", false))
        {
            var definitions = await Db.Queryable<ProcessBoardConfigEntity>().Where(x => x.Kind == "Line").ToListAsync();
            lines.AddRange(definitions.Select(x => new ResourceChoice($"process:{x.Id}", x.Name, $"工艺看板 · {x.Code}")));
            foreach (var definition in definitions.Select(ProcessBoardService.Read))
                sources.AddRange(definition.Devices.Where(x => !x.FixedValue.HasValue)
                    .Select(x => new ResourceChoice(x.TenantMark + "\u001f" + x.DeviceMark, x.DeviceMark, x.TenantMark)));
        }
        if (Db.DbMaintenance.IsAnyTable("EdgeDashboardLineConfig", false))
            lines.AddRange((await Db.Queryable<EdgeDashboardLineConfigEntity>().Where(x => x.IsDelete == 0).ToListAsync())
                .Select(x => new ResourceChoice(x.LineCode, x.LineName, $"生产看板 · {x.LineCode}")));
        if (Db.DbMaintenance.IsAnyTable("Project", false))
            projects.AddRange((await Db.Queryable<ProjectEntity>().Where(x => x.IsDelete == 0)
                .Select(x => new { x.ProjectCode, x.ProjectName }).ToListAsync())
                .Select(x => new ResourceChoice(x.ProjectCode, x.ProjectName, x.ProjectCode)));
        if (Db.DbMaintenance.IsAnyTable("EdgeGatewayDevice", false))
            devices.AddRange((await Db.Queryable<EdgeDeviceEntity>().Where(x => x.IsDelete == 0)
                .Select(x => new { x.DeviceCode, x.DeviceName }).ToListAsync())
                .Select(x => new ResourceChoice(x.DeviceCode, x.DeviceName, x.DeviceCode)));
        if (Db.DbMaintenance.IsAnyTable("EdgeGatewayRealtimeDeviceSnapshot", false))
            sources.AddRange((await Db.Queryable<EdgeRealtimeDeviceSnapshotEntity>()
                .Where(x => x.TenantMark != null && x.TenantMark != "")
                .Select(x => new { x.TenantMark, x.DeviceCode }).ToListAsync())
                .Select(x => new ResourceChoice(x.TenantMark + "\u001f" + x.DeviceCode, x.DeviceCode, x.TenantMark!)));
        return new
        {
            LineCodes = lines.DistinctBy(x => x.Value).ToList(),
            ProjectCodes = projects.DistinctBy(x => x.Value).ToList(),
            DeviceCodes = devices.DistinctBy(x => x.Value).ToList(),
            SourceKeys = sources.DistinctBy(x => x.Value).ToList()
        };
    }
}
