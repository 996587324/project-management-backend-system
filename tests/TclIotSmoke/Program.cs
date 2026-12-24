using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.SqlClient;
using Model.EdgeGateway;
using Service;
using SqlSugar;
using Interface;
using Model.SystemApplications;
using System.Reflection;

var database = "CodexTclIot_" + Guid.NewGuid().ToString("N");
var server = @"Server=(localdb)\MSSQLLocalDB;Integrated Security=true;Encrypt=false;Connect Timeout=15";
await using var master = new SqlConnection(new SqlConnectionStringBuilder(server) { InitialCatalog = "master" }.ConnectionString);
await master.OpenAsync();
await new SqlCommand($"CREATE DATABASE [{database}]", master).ExecuteNonQueryAsync();
try
{
    using var scope = new SqlSugarScope(new ConnectionConfig
    {
        ConfigId = "calmadmin", DbType = SqlSugar.DbType.SqlServer, InitKeyType = InitKeyType.Attribute,
        IsAutoCloseConnection = true, ConnectionString = new SqlConnectionStringBuilder(server) { InitialCatalog = database }.ConnectionString
    });
    var db = scope.GetConnectionScope("calmadmin");
    db.CodeFirst.InitTables<EdgeRealtimeDeviceSnapshotEntity, EdgeRealtimeDeviceFieldLatestEntity, EdgeDashboardModelFieldCatalogEntity>();
    await db.Insertable(new EdgeRealtimeDeviceSnapshotEntity { TenantMark = "old", DeviceCode = "old", DataListJson = "[]" }).ExecuteCommandAsync();
    await db.Ado.ExecuteCommandAsync("ALTER TABLE EdgeGatewayRealtimeDeviceSnapshot DROP COLUMN SourceKind");
    await db.Ado.ExecuteCommandAsync("""
        CREATE TABLE EdgeTclIotConnection (
          Id int IDENTITY PRIMARY KEY, Name nvarchar(128) NOT NULL, ProtectedToken nvarchar(max) NOT NULL,
          Enabled bit NOT NULL, Version int NOT NULL, AuthStatus varchar(32) NOT NULL);
        INSERT EdgeTclIotConnection (Name,ProtectedToken,Enabled,Version,AuthStatus)
          VALUES (N'legacy','legacy-token',0,1,'NotTested');
        """);
    TclIotSchema.Initialize(db);
    await db.Ado.ExecuteCommandAsync("ALTER TABLE EdgeTclIotDevice DROP COLUMN NextCatalogAtUtc,LastCatalogAtUtc,CatalogLeaseUntilUtc,CatalogError");
    await db.Insertable(new TclIotDevice { DeviceMark="legacy",Name="old",PollIntervalSeconds=30,Enabled=true })
        .IgnoreColumns(x=>new {x.NextCatalogAtUtc,x.LastCatalogAtUtc,x.CatalogLeaseUntilUtc,x.CatalogError}).ExecuteCommandAsync();
    TclIotSchema.Initialize(db);
    TclIotSchema.Initialize(db);
    var previousDevice = await db.Queryable<TclIotDevice>().FirstAsync(x=>x.DeviceMark=="legacy");
    Check(previousDevice.PollIntervalSeconds==30 && previousDevice.NextCatalogAtUtc!=null && previousDevice.LastCatalogAtUtc==null,
        "legacy device retains settings and gains schedule without fake success");
    await db.Deleteable<TclIotDevice>().Where(x=>x.Id==previousDevice.Id).ExecuteCommandAsync();
    Check((await db.Queryable<EdgeRealtimeDeviceSnapshotEntity>().FirstAsync()).SourceKind == null, "repeatable old schema migration preserves snapshot");
    var legacy = await db.Queryable<TclIotConnection>().FirstAsync(x => x.Name == "legacy");
    Check(legacy.AutoRenew == null && legacy.LastRefreshAtUtc == null && legacy.ProtectedToken == "legacy-token", "old connections migrate without fake timestamps or changing credentials");
    Check(await db.Ado.GetIntAsync("SELECT COUNT(*) FROM sys.columns WHERE object_id=OBJECT_ID('EdgeTclIotConnection') AND name IN ('AutoRenew','LoginUser','ProtectedPassword','RefreshIntervalMinutes','NextRefreshAtUtc','LastRefreshAtUtc','RefreshStatus','RefreshError','RefreshLeaseOwner','RefreshLeaseUntilUtc') AND is_nullable=1") == 10, "all new connection columns are nullable after repeatable migration");
    using var handler = new PlatformHandler();
    using var http = new HttpClient(handler);
    var protection = new EphemeralDataProtectionProvider();
    var service = new TclIotService(scope, protection, new TclIotClient(http));
    var connectionId = await service.SaveConnectionAsync(new() { Name = "test", Token = "test-token", Enabled = true });
    var connection = await db.Queryable<TclIotConnection>().InSingleAsync(connectionId);
    Check(connection.ProtectedToken != "test-token" && !JsonSerializer.Serialize(await service.ConnectionsAsync()).Contains("test-token"), "credential encrypted and omitted from API");
    var api = new calmadmin.Controllers.TclIotController(service,
        DispatchProxy.Create<ISystemApplicationService, AccessProxy>(), DispatchProxy.Create<IEdgeGatewayFeatureService, FeatureProxy>());
    try { await api.Connections(); throw new Exception("accepted ordinary user"); }
    catch (UnauthorizedAccessException) { Check(true, "ordinary users cannot read account connection configuration"); }
    try { await api.ImportConfiguration(null!, null, default); throw new Exception("ordinary user imported IoT configuration"); }
    catch (UnauthorizedAccessException) { Check(true, "ordinary users cannot import IoT configuration"); }
    try { await api.ExportConfiguration(default); throw new Exception("ordinary user exported IoT configuration"); }
    catch (UnauthorizedAccessException) { Check(true, "ordinary users cannot export IoT configuration"); }
    try { await api.Sources(new EdgeSourceRouter(scope)); throw new Exception("ordinary user read source policies"); }
    catch (UnauthorizedAccessException) { Check(true,"source management denies ordinary users"); }
    AccessProxy.Access = new ApplicationAccessContext { UserId = "admin", PlatformAdministrator = true, AllResources = true, Permissions = new() { "EdgeGatewayConsole" } };
    Check(!JsonSerializer.Serialize(await api.Connections()).Contains("ProtectedToken"), "controller response excludes encrypted and plaintext credentials");
    var id = await service.SaveDeviceAsync(new() { ConnectionId = connectionId, Name = "test", TenantMark = "geek", ModelMark = "model", DeviceMark = "device", PlatformDeviceId = "2127337486792863745" });
    var device = await service.DeviceAsync(id);
    Check(device.LastSuccessAtUtc == null && device.LeaseUntilUtc == null && !device.Enabled, "new device persists nullable times without fake values");
    Check(device.PollIntervalSeconds==180 && (await service.DueCatalogAsync()).Contains(id),"new device queues initial catalog with 180 second interval");
    var parameters = await service.SyncParametersAsync(id, default, true);
    Check(parameters.Count == 101 && handler.MetadataCalls == 2, "metadata pagination loads every parameter");
    device = await service.DeviceAsync(id);
    foreach (var parameter in parameters) parameter.Enabled = parameter.ParamMark is "p0" or "p1";
    await service.SaveParametersAsync(id, new() { Version = device.Version, Parameters = parameters });
    device = await service.DeviceAsync(id);
    await service.SaveDeviceAsync(new() { Id = id, Version = device.Version, ConnectionId = connectionId, Name = "test",
        TenantMark = "geek", ModelMark = "model", DeviceMark = "device", PlatformDeviceId = "2127337486792863745", Enabled = true });
    Check((await service.DueAsync(8)).Contains(id), "enabled device is scheduled with account-level admission");
    if (args.Contains("--catalog-only"))
    {
        var saved = await service.DeviceAsync(id);
        Check(saved.LastCatalogAtUtc.HasValue && saved.NextCatalogAtUtc?.Hour==18 && !(await service.DueCatalogAsync()).Contains(id),
            "daily schedule at 02:00 China time");
        await service.SyncParametersAsync(id,default);
        Check((await service.DeviceAsync(id)).Version==saved.Version,"unchanged catalog does not invalidate edits");
        parameters[0].DisplayName="manual";
        parameters[0].ValueType="String";
        await service.SaveParametersAsync(id,new(){Version=saved.Version,Parameters=parameters});
        handler.ReplaceFirst=true;
        Check(await service.QueueCatalogAsync([id, int.MaxValue])==1 && (await service.DueCatalogAsync()).Contains(id),"batch sync scheduled");
        using (var services = new ServiceCollection().AddSingleton(service)
            .AddSingleton(DispatchProxy.Create<IEdgeGatewayFeatureService, FeatureProxy>()).BuildServiceProvider())
        using (var worker = new calmadmin.HostedServices.TclIotCatalogHostedService(
            services.GetRequiredService<IServiceScopeFactory>(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<calmadmin.HostedServices.TclIotCatalogHostedService>.Instance))
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await worker.StartAsync(deadline.Token);
            while ((await service.DeviceAsync(id)).Version == saved.Version + 1)
                await Task.Delay(50, deadline.Token);
            await worker.StopAsync(default);
        }
        var result = TclIotService.Parameters(await service.DeviceAsync(id));
        Check(result[0].Missing && result[0].Enabled && !result[2].Enabled && result.Last().ParamMark=="new" && result.Last().Enabled,
            "missing and added fields retain original preferences");
        await service.PollAsync(id,true,default);
        Check(handler.LastRequestedFields.SequenceEqual(new[]{"p1","new"}),"poll excludes missing fields and collects additions");
        handler.ReplaceFirst=false;
        result=await service.SyncParametersAsync(id,default);
        Check(!result[0].Missing && result[0].ValueType=="String" && result[0].DisplayName=="manual" && result[0].Enabled,
            "restored field retains manual name, type and selection");
        Check((await service.CatalogChangesAsync(id)).Count==3,"catalog change history");
        handler.Incomplete=true;
        var before=await service.DeviceAsync(id);
        try {await service.SyncParametersAsync(id,default);throw new Exception("partial catalog accepted");}
        catch(InvalidOperationException){}
        var after=await service.DeviceAsync(id);
        Check(before.ParametersJson==after.ParametersJson && after.CatalogError!=null && after.CatalogLeaseUntilUtc==null &&
            after.NextCatalogAtUtc>DateTime.UtcNow.AddMinutes(14),"failed sync preserves catalog and schedules retry");
        using var archive = await service.ExportConfigurationAsync(default);
        await db.Deleteable<TclIotDevice>().Where(x => x.Id == id).ExecuteCommandAsync();
        var plan = await service.ImportConfigurationAsync(archive, null, default);
        archive.Position = 0;
        await service.ImportConfigurationAsync(archive, plan.Confirmation, default);
        var imported = await db.Queryable<TclIotDevice>().FirstAsync(x => x.DeviceMark == "device");
        var inactive = TclIotService.Parameters(imported).Single(x => x.ParamMark == "new");
        Check(imported.PollIntervalSeconds == 180 && inactive.Missing && inactive.Enabled,
            "Excel round trip preserves interval and inactive field preferences");
        Console.WriteLine("ALL CATALOG CHECKS PASSED");
        return;
    }
    await service.PollAsync(id, true, default);
    var snapshot = await db.Queryable<EdgeRealtimeDeviceSnapshotEntity>().FirstAsync(x => x.DeviceCode == "device");
    Check(snapshot.SourceKind == "TclIot" && snapshot.MessageId == null && snapshot.SourceTimestamp == null && snapshot.DataListJson.Contains("\"p0\":false"), "string false becomes Boolean without fabricated source event time");
    Check(handler.LastRequestedFields.SequenceEqual(new[] { "p0", "p1" }), "only selected parameter marks requested");
    Check(await db.Queryable<EdgeDashboardModelFieldCatalogEntity>().AnyAsync(x => x.SourcePath == "/data/p0" && x.ValueType == "Boolean"), "existing card JSON Pointer paths and model catalog reusable");
    for (var index = 0; index < 6; index++) await service.PollAsync(id, true, default);
    Check((await service.RecentAsync(id)).Count == 5, "hard overwrite retains exactly five successful snapshots");
    handler.InvalidBoolean = true;
    await service.PollAsync(id, true, default);
    var issue = (await service.RecentAsync(id))[0];
    Check(issue.IssuesJson.Contains("p0") && (await db.Queryable<EdgeRealtimeDeviceFieldLatestEntity>().FirstAsync(x => x.SourcePath == "/data/p0")).ValueJson == "false", "invalid Boolean marked in quality issues and preserves last known value");
    handler.InvalidBoolean = false;
    await SourceChecks.Run(scope, protection, http, id);
    if (args.Contains("--sources-only"))
    {
        Console.WriteLine("ALL SOURCE CHECKS PASSED");
        return;
    }
    handler.WrongIdentity = true;
    var previous = (await service.DeviceAsync(id)).LastSuccessAtUtc;
    await Reject(() => service.PollAsync(id, true, default), "wrong upstream device rejected");
    Check((await service.DeviceAsync(id)).LastSuccessAtUtc == previous, "identity failure cannot overwrite latest success");
    handler.WrongIdentity = false;
    handler.AuthExpired = true;
    await Reject(() => service.PollAsync(id, true, default), "HTTP 200 business 401 rejected");
    Check((await db.Queryable<TclIotConnection>().InSingleAsync(connectionId)).AuthStatus == "Expired" && (await service.RecentAsync(id)).Count == 5 && (await service.DueAsync(8)).Count == 0, "expired account suspends scheduler without clearing snapshots");
    handler.AuthExpired = false;
    connection = await db.Queryable<TclIotConnection>().InSingleAsync(connectionId);
    await service.SaveConnectionAsync(new() { Id = connectionId, Version = connection.Version, Name = "test", Token = "test-token", Enabled = true });
    handler.BeforeSnapshot = async () =>
    {
        var current = await service.DeviceAsync(id);
        await service.SaveDeviceAsync(new()
        {
            Id = id, Version = current.Version, ConnectionId = connectionId, Name = "updated", TenantMark = "geek", ModelMark = "model",
            DeviceMark = "device", PlatformDeviceId = "2127337486792863745", PollIntervalSeconds = 10
        });
    };
    previous = (await service.DeviceAsync(id)).LastSuccessAtUtc;
    await Reject(() => service.PollAsync(id, true, default), "configuration changes fence old in-flight request");
    Check((await service.DeviceAsync(id)).LastSuccessAtUtc == previous, "version conflict rolls back the snapshot transaction");
    handler.BeforeSnapshot = null;
    var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    handler.BeforeSnapshot = async () => { arrived.SetResult(); await release.Task; };
    var first = service.PollAsync(id, true, default);
    await arrived.Task;
    await Reject(() => service.PollAsync(id, true, default), "concurrent manual requests share database lease");
    release.SetResult(); await first;
    Check((await service.DeviceAsync(id)).LeaseOwner == null, "completed work releases lease for restart recovery");
    handler.BeforeSnapshot = null;
    connection = await db.Queryable<TclIotConnection>().InSingleAsync(connectionId);
    await service.SaveConnectionAsync(new() { Id = connectionId, Version = connection.Version, Name = "test", Enabled = true });
    Check((await db.Queryable<TclIotConnection>().InSingleAsync(connectionId)).ProtectedToken == connection.ProtectedToken, "blank credential preserves encrypted token");
    Check((bool)TclIotClient.Decode("false", "Boolean")! == false && (double)TclIotClient.Decode("1.25", "Number")! == 1.25, "typed decoding is culture independent");
    try { TclIotClient.Decode("NaN", "Number"); throw new Exception("accepted NaN"); } catch (FormatException) { }
    Check(TclIotClient.Decode("""{"alarm1":0}""", "Object") is Newtonsoft.Json.Linq.JObject obj && (int?)obj["alarm1"] == 0 &&
        TclIotClient.Decode("""[{"result":true}]""", "Array") is Newtonsoft.Json.Linq.JArray array && (bool?)array[0]["result"] == true,
        "structured parameters retain nested paths and array values");
    foreach (var malformed in new[] { null, "[]", "{", """{"key":0,"key":1}""" })
    {
        try { TclIotClient.Decode(malformed, "Object"); throw new Exception("accepted invalid object"); }
        catch (FormatException) { }
    }
    await AuthenticationChecks.RunAsync(scope, protection);
    var exportDevice = await service.DeviceAsync(id);
    await service.SaveParametersAsync(id, new() { Version = exportDevice.Version, Parameters = [
        new() { ParamMark = " cumulative_gas_flow", DisplayName = "=1+2", ValueType = "Number", Enabled = false }
    ] });
    var download = (Microsoft.AspNetCore.Mvc.FileStreamResult)await api.ExportConfiguration(default);
    using (download.FileStream)
    using (var workbook = new NPOI.XSSF.UserModel.XSSFWorkbook(download.FileStream))
    {
        var devices = workbook.GetSheet("采集设备");
        var fields = workbook.GetSheet("采集参数");
        Check(workbook.NumberOfSheets == 3 && devices.LastRowNum == await db.Queryable<TclIotDevice>().CountAsync() &&
            devices.GetRow(1).GetCell(6).StringCellValue == "2127337486792863745", "export includes disabled devices and exact text IDs");
        var exportedParam = fields.GetRow(1);
        Check(exportedParam.GetCell(5).StringCellValue == " cumulative_gas_flow" && exportedParam.GetCell(6).CellType == NPOI.SS.UserModel.CellType.String &&
            exportedParam.GetCell(6).StringCellValue == "=1+2" && exportedParam.GetCell(8).StringCellValue == "否", "parameter identity, literal labels and selection survive export");
        var secrets = (await db.Queryable<TclIotConnection>().ToListAsync()).SelectMany(c =>
            new[] { c.ProtectedToken, c.ProtectedPassword, c.LoginUser, "test-token", "secret-password" })
            .Where(v => !string.IsNullOrEmpty(v)).ToHashSet();
        for (int i = 0; i < workbook.NumberOfSheets; i++)
        {
            var sheet = workbook.GetSheetAt(i);
            for (int row = 0; row <= sheet.LastRowNum; row++)
                if (sheet.GetRow(row).Cells.Any(cell => secrets.Contains(cell.ToString()))) throw new Exception("credential exported");
        }
        Check(true, "export excludes login names, passwords and tokens");
    }
    using var exported = await service.ExportConfigurationAsync(default);
    async Task<TclIotService.ImportResult> Import(string? confirmation = null)
    {
        exported.Position = 0;
        return await service.ImportConfigurationAsync(exported, confirmation, default);
    }
    var duplicate = await Import();
    Check(duplicate.Added == 0 && duplicate.Skipped > 0, "existing devices skipped");
    await db.Deleteable<TclIotDevice>().Where(x => x.Id == id).ExecuteCommandAsync();
    var preview = await Import();
    Check(preview.Added == 1 && !await db.Queryable<TclIotDevice>().AnyAsync(x => x.Id == id), "preview is read-only");
    try { await Import(duplicate.Confirmation); throw new Exception("accepted stale preview"); }
    catch (ArgumentException) { Check(true, "stale import rejected"); }
    await Import(preview.Confirmation);
    var restored = await db.Queryable<TclIotDevice>().FirstAsync(x => x.DeviceMark == "device");
    Check(restored.ConnectionId == connectionId && restored.PlatformDeviceId == "2127337486792863745" &&
        TclIotService.Parameters(restored).First().ParamMark == " cumulative_gas_flow" && (await Import()).Added == 0,
        "import preserves text IDs, exact marks, local connections and is idempotent");
    if (args.Length > 0)
    {
        using var file = File.OpenRead(args[0]);
        var full = await service.ImportConfigurationAsync(file,null,default);
        file.Position = 0;
        await service.ImportConfigurationAsync(file,full.Confirmation,default);
        file.Position = 0;
        var again = await service.ImportConfigurationAsync(file,null,default);
        Check(again.Added == 0 && again.Skipped == full.Added && full.Scheduled == 0 &&
            !(await db.Queryable<TclIotConnection>().FirstAsync(x=>x.Name==full.NewConnections[0])).Enabled,
            $"imported {full.Added} devices {full.Parameters} parameters, repeated import skips all, new connection disabled");
    }
    Console.WriteLine("ALL TCL IOT CHECKS PASSED");
}
finally
{
    SqlConnection.ClearAllPools();
    await new SqlCommand($"ALTER DATABASE [{database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{database}]", master).ExecuteNonQueryAsync();
}

static void Check(bool value, string message) { if (!value) throw new Exception(message); Console.WriteLine("PASS " + message); }
static async Task Reject(Func<Task> action, string message)
{
    try { await action(); } catch (InvalidOperationException) { Console.WriteLine("PASS " + message); return; }
    throw new Exception(message);
}

sealed class PlatformHandler : HttpMessageHandler
{
    public int MetadataCalls { get; private set; }
    public bool ReplaceFirst { get; set; }
    public bool Incomplete { get; set; }
    public bool InvalidBoolean { get; set; }
    public bool WrongIdentity { get; set; }
    public bool AuthExpired { get; set; }
    public string[] LastRequestedFields { get; private set; } = [];
    public Func<Task>? BeforeSnapshot { get; set; }
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.Headers.Authorization?.Parameter != "test-token") throw new Exception("missing credential");
        object result;
        if (AuthExpired) result = new { code = 401, msg = "credential-invalid" };
        else if (request.Method == HttpMethod.Get)
        {
            MetadataCalls++;
            var second = request.RequestUri!.Query.Contains("pageNo=2");
            result = new { code = 0, data = new { total = 101, records = Enumerable.Range(second ? 100 : 0, second ? (Incomplete ? 0 : 1) : 100).Select(i => new { paramMark = i==0 && ReplaceFirst ? "new" : "p" + i, paramType = 5 }).ToArray() } };
        }
        else
        {
            if (BeforeSnapshot != null) await BeforeSnapshot();
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            LastRequestedFields = body.RootElement.GetProperty("deviceParams").EnumerateArray().Select(x => x.GetString()!).ToArray();
            result = new { code = 0, data = new { tenantMark = "geek", deviceMark = WrongIdentity ? "other" : "device", deviceModelMark = "model", deviceParams = new[]
            { new { paramMark = "p1", paramValue = "true", ts = "2026-12-11T00:00:00Z" }, new { paramMark = "p0", paramValue = InvalidBoolean ? "unexpected" : "false", ts = "2026-12-11T00:00:00Z" } } } };
        }
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(result), Encoding.UTF8, "application/json") };
    }
}

public class AccessProxy : DispatchProxy
{
    public static ApplicationAccessContext Access = new();
    protected override object? Invoke(MethodInfo? method, object?[]? args) =>
        method!.Name == "GetAccessAsync" ? Task.FromResult(Access) : throw new NotSupportedException();
}
public class FeatureProxy : DispatchProxy
{
    protected override object? Invoke(MethodInfo? method, object?[]? args) =>
        method!.Name == "IsEnabledAsync" ? Task.FromResult(true) : Task.CompletedTask;
}
