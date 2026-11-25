using System.Text.Json;
using Model.SystemApplications;
using SqlSugar;

namespace Service;

internal static class AuthorizationRevisions
{
    internal static Task CaptureAsync(ISqlSugarClient db, SysApplicationGrantTemplateEntity row, string actorId) =>
        CaptureAsync(db, "template", row.Id, row.Version, new ApplicationTemplateDto
        {
            Id = row.Id, Name = row.Name, Version = row.Version,
            Grant = JsonSerializer.Deserialize<ApplicationGrantDto>(row.DefinitionJson)!
        }, actorId);

    internal static Task CaptureAsync(ISqlSugarClient db, SysApplicationResourceGroupEntity row, string actorId) =>
        CaptureAsync(db, "resource-group", row.Id, row.Version, new ApplicationResourceGroupDto
        {
            Id = row.Id, Name = row.Name, AppCode = row.AppCode, Version = row.Version,
            Scope = JsonSerializer.Deserialize<ApplicationResourceScope>(row.ScopeJson)!
        }, actorId);

    private static async Task CaptureAsync(ISqlSugarClient db, string kind, string id, int version, object definition, string actorId)
    {
        if (await db.Queryable<SysApplicationAuthorizationRevisionEntity>()
                .AnyAsync(x => x.Kind == kind && x.EntityId == id && x.Version == version)) return;
        await db.Insertable(new SysApplicationAuthorizationRevisionEntity
        {
            Kind = kind, EntityId = id, Version = version,
            DefinitionJson = JsonSerializer.Serialize(definition), ActorId = actorId, RecordedAtUtc = DateTime.UtcNow
        }).ExecuteCommandAsync();
    }
}
