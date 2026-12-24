using Interface;
using MQTTnet;
using MQTTnet.Client;
using MQTTnet.Server;
using System.Net;
using calmadmin.HostedServices;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;
using Model.EdgeGateway;
using Service;
using SqlSugar;
using System.Reflection;

static class SourceChecks
{
    public class InterruptedDashboard : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? method, object?[]? args) =>
            throw new InvalidOperationException("simulate failure after statistics");
    }
    public static async Task Run(SqlSugarScope scope, IDataProtectionProvider provider, HttpClient http, int id)
    {
        var db = scope.GetConnectionScope("calmadmin");
        db.CodeFirst.InitTables(typeof(EdgeDashboardRobotBindingEntity), typeof(EdgeDashboardRobotFieldBindingEntity),
            typeof(EdgeDashboardRobotStateRuleEntity), typeof(EdgeDashboardRobotDailyStatisticEntity),
            typeof(EdgeDashboardRobotRuntimeStateEntity), typeof(EdgeDashboardRobotFaultRecordEntity),
            typeof(EdgeDashboardDeviceBindingEntity), typeof(EdgeDashboardDeviceFieldBindingEntity),
            typeof(EdgeDashboardLineOutputBindingEntity), typeof(EdgeDashboardLineOutputDailyStatisticEntity),
            typeof(EdgeDashboardDeviceCardEntity), typeof(EdgeDashboardDeviceCardFieldEntity),
            typeof(EdgeDashboardDeviceCardTraceStateEntity), typeof(EdgeDashboardDeviceCardChangeRecordEntity),
            typeof(EdgeDashboardDeviceCardAlertStateEntity), typeof(EdgeDashboardDeviceCardAlertRecordEntity),
            typeof(EdgeDashboardModelAlarmRuleEntity), typeof(EdgeDashboardModelStatePriorityEntity),
            typeof(EdgeDashboardModelFieldDisplayMappingEntity), typeof(EdgeDeviceCardPushRuleEntity));
        var router = new EdgeSourceRouter(scope);
        var iot = new TclIotService(scope, provider, new TclIotClient(http), router: router);
        var stats = new EdgeDashboardTelemetryProcessor(scope, NullLogger<EdgeDashboardTelemetryProcessor>.Instance, router);
        var mapper = new AutoMapper.MapperConfiguration(c => c.AddProfile<上传MES.Config.AutoMapperConfigs>()).CreateMapper();
        var dashboard = new EdgeDashboardService(scope, mapper, router);
        var receiver = new EdgeRealtimeDataService(scope, mapper, DispatchProxy.Create<IEdgeGatewayFeatureService, FeatureProxy>(),
            stats, dashboard, NullLogger<EdgeRealtimeDataService>.Instance, router: router);
        async Task Drain()
        {
            while (await router.DrainAsync(stats, dashboard, default) > 0) { }
            Check(await db.Queryable<EdgePendingSample>().CountAsync() == 0, "queue drained");
        }
        var robot = await db.Insertable(new EdgeDashboardRobotBindingEntity
        {
            TenantMark = "geek",
            DeviceMark = "oldDevice",
            LineCode = "line",
            RobotCode = "R",
            RobotName = "R"
        }).ExecuteReturnBigIdentityAsync();
        await db.Insertable(new EdgeDashboardRobotStateRuleEntity
        {
            RobotBindingId = robot,
            RuleCode = "run",
            RuleName = "run",
            TargetState = EdgeDashboardConstants.Running,
            SourcePath = "/data/p1",
            CompareValue = "true"
        }).ExecuteCommandAsync();
        EdgeRealtimeDataReceiveDto Data(string key, string message, int count) => new()
        {
            TenantMark = "geek",
            DeviceMark = key,
            ModelMark = "model",
            MessageId = message,
            Data = new() { { "p1", false }, { "count", count } }
        };
        await db.Insertable(new EdgeRealtimeDeviceSnapshotEntity
        {
            TenantMark = "geek",
            DeviceCode = "oldDevice",
            ModelMark = "model",
            DataListJson = "[]",
            DataTime = DateTime.Now.AddMinutes(-1)
        }).ExecuteCommandAsync();
        await receiver.ReceiveMqttAsync(Data("oldDevice", "other-source", 41), default);
        Check(!await db.Queryable<EdgePendingSample>().AnyAsync(), "old snapshot without SourceKind defaults to HTTP");
        await receiver.ReceiveAsync(Data("oldDevice", "start", 0), default);
        await Drain();
        var old = await db.Queryable<EdgeRealtimeDeviceSnapshotEntity>().FirstAsync(x => x.DeviceCode == "oldDevice");
        var api = new calmadmin.Controllers.TclIotController(iot, DispatchProxy.Create<ISystemApplicationService, AccessProxy>(),
            DispatchProxy.Create<IEdgeGatewayFeatureService, FeatureProxy>());
        await api.SaveSources(router, [new("geek", "oldDevice", 0, "Keep", "device")]);
        try
        {
            await api.SaveSources(router, [new("geek", "oldDevice", 1, "Http", "device"), new("geek", "device", 0, "TclIot", "")]);
            throw new Exception("alias collision accepted");
        }
        catch (ArgumentException) { }
        Check(await db.Queryable<EdgeSourcePolicy>().AnyAsync(x => x.DeviceMark == "oldDevice" && x.Revision == 1 && x.Mode == "Keep"),
            "batch rollback on alias collision");
        await iot.PollAsync(id, true, default);
        Check((await db.Queryable<EdgeRealtimeDeviceSnapshotEntity>().InSingleAsync(old.Id)).SourceKind == "Http", "shadow leaves old HTTP snapshot unchanged");
        await router.SaveAsync([new("geek", "oldDevice", 1, "TclIot", "device")], "admin");
        await iot.PollAsync(id, true, default);
        await receiver.ReceiveAsync(Data("oldDevice", "standby", 5), default);
        await Drain();
        var runtime = await dashboard.GetLineRuntimeAsync("line");
        Check(runtime.Robots.Single().Status == EdgeDashboardConstants.Running && runtime.Robots.Single().BindingId == robot,
            "IoT drives original robot via alias with unchanged binding ID");
        Check((await db.Queryable<EdgeRealtimeDeviceSnapshotEntity>().InSingleAsync(old.Id)).SourceKind == "TclIot", "standby cannot replace active source");
        try { await router.SaveAsync([new("geek", "oldDevice", 1, "Http", "")], "admin"); throw new Exception("stale policy accepted"); }
        catch (ArgumentException) { }
        await router.SaveAsync([new("geek", "oldDevice", 2, "Keep", "")], "admin");
        await receiver.ReceiveAsync(Data("oldDevice", "restored", 6), default);
        await Drain();
        Check((await db.Queryable<EdgeRealtimeDeviceSnapshotEntity>().InSingleAsync(old.Id)).SourceKind == "Http", "restore original HTTP source");
        await db.Insertable(new EdgeDashboardLineOutputBindingEntity
        {
            LineCode = "out",
            DeviceMark = "meter",
            TenantMark = "geek",
            SourcePath = "/data/count",
            FieldName = "count"
        }).ExecuteCommandAsync();
        var card = await db.Insertable(new EdgeDashboardDeviceCardEntity
        {
            TenantMark = "geek",
            DeviceMark = "meter",
            LineCode = "out",
            CardName = "meter",
            ModelMark = "model"
        }).ExecuteReturnBigIdentityAsync();
        await db.Insertable(new EdgeDashboardDeviceCardFieldEntity
        {
            CardId = card,
            FieldCode = "count",
            SourcePath = "/data/count",
            TraceEnabled = true
        }).ExecuteCommandAsync();
        await receiver.ReceiveAsync(Data("meter", "a", 100), default);
        await receiver.ReceiveAsync(Data("meter", "b", 103), default);
        await receiver.ReceiveAsync(Data("meter", "b", 103), default);
        await receiver.ReceiveMqttAsync(Data("meter", "c", 6000), default);
        Check(await db.Queryable<EdgePendingSample>().CountAsync() == 2, "duplicate and standby excluded");
        await router.SaveAsync([new("geek", "meter", 0, "Mqtt", "")], "admin");
        await receiver.ReceiveMqttAsync(Data("meter", "d", 6001), default);
        await receiver.ReceiveMqttAsync(Data("meter", "e", 6003), default);
        await Drain();
        Check(await db.Queryable<EdgeDashboardDeviceCardChangeRecordEntity>().CountAsync() == 3, "card trace only follows active samples");
        var quantity = await dashboard.GetLineOutputAsync("out");
        Check(quantity.TodayQuantity == 5, "HTTP +3, MQTT rebaseline +2, query does not double count");
        await receiver.ReceiveMqttAsync(Data("meter", "f", 6004), default);
        try { await router.DrainAsync(stats, DispatchProxy.Create<IEdgeDashboardService, InterruptedDashboard>(), default); }
        catch (InvalidOperationException) { }
        Check(await db.Queryable<EdgePendingSample>().CountAsync(x => x.Failures == 1) == 1 &&
            (await dashboard.GetLineOutputAsync("out")).TodayQuantity == 5, "failure rolls back stats and retains sample");
        await db.Ado.ExecuteCommandAsync("UPDATE EdgeDashboardPendingSample SET DueUtc=DATEADD(second,-1,SYSUTCDATETIME())");
        router = new EdgeSourceRouter(scope);
        await Drain();
        Check((await dashboard.GetLineOutputAsync("out")).TodayQuantity == 6 &&
            await db.Queryable<EdgeDashboardDeviceCardChangeRecordEntity>().CountAsync() == 4, "restart retries once");
        await router.SaveAsync([new("geek", "meter", 1, "PreferLegacy", "")], "admin");
        await receiver.ReceiveAsync(Data("meter", "g", 108), default);
        await receiver.ReceiveMqttAsync(Data("meter", "h", 6005), default);
        Check(await db.Queryable<EdgePendingSample>().CountAsync() == 1, "fresh HTTP primary blocks MQTT");
        await db.Ado.ExecuteCommandAsync("UPDATE EdgeDeviceSourceCheckpoint SET SeenAtUtc=DATEADD(minute,-10,SYSUTCDATETIME()) WHERE Kind='Http'");
        await receiver.ReceiveMqttAsync(Data("meter", "i", 6006), default);
        await receiver.ReceiveAsync(Data("meter", "j", 109), default);
        var mismatch = Data("meter", "k", 110);
        mismatch.ModelMark = "other";
        await receiver.ReceiveAsync(mismatch, default);
        Check(await db.Queryable<EdgePendingSample>().CountAsync() == 3, "timeout takeover, primary recovery, model protection");
        await Drain();
        Check((await dashboard.GetLineOutputAsync("out")).TodayQuantity == 6, "all switches reset baseline");
        var json = Newtonsoft.Json.JsonConvert.SerializeObject(await api.Sources(router));
        Check(json.Contains("oldDevice") && !json.Contains("LatestJson") && !json.Contains("ProtectedToken") &&
            (await db.Queryable<EdgeSourceChange>().CountAsync()) >= 4, "admin overview and audit");
        await Broker(receiver, db);
        await Drain();
    }

    static async Task Broker(EdgeRealtimeDataService receiver, ISqlSugarClient db)
    {
        using var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        var factory = new MqttFactory();
        using var broker = factory.CreateMqttServer(new MqttServerOptionsBuilder().WithDefaultEndpoint()
            .WithDefaultEndpointBoundIPAddress(IPAddress.Loopback).WithDefaultEndpointPort(port)
            .WithDefaultEndpointBoundIPV6Address(IPAddress.IPv6Loopback).Build());
        var subscribed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        broker.ClientSubscribedTopicAsync += _ => { subscribed.TrySetResult(); return Task.CompletedTask; };
        await broker.StartAsync();
        const string prefix = "EdgeGateway:RealtimeMqtt:0:";
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [prefix + "TenantMark"] = "geek",
            [prefix + "DeviceMarks:0"] = "allowed",
            [prefix + "Endpoint"] = "mqtt://127.0.0.1:" + port,
            [prefix + "Topic"] = "test/telemetry",
            [prefix + "Enabled"] = "true"
        }).Build();
        using var services = new ServiceCollection().AddSingleton(receiver)
            .AddSingleton(DispatchProxy.Create<IEdgeGatewayFeatureService, FeatureProxy>()).BuildServiceProvider();
        using var worker = new EdgeMqttRealtimeHostedService(config, services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<MqttSourceAdapter>.Instance, NullLogger<EdgeMqttRealtimeHostedService>.Instance);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await worker.StartAsync(timeout.Token);
        try
        {
            await subscribed.Task.WaitAsync(timeout.Token);
            using var publisher = factory.CreateMqttClient();
            await publisher.ConnectAsync(new MqttClientOptionsBuilder().WithTcpServer("127.0.0.1", port).Build(), timeout.Token);
            foreach (var device in new[] { "blocked", "allowed" })
                await publisher.PublishAsync(new MqttApplicationMessageBuilder().WithTopic("test/telemetry")
                    .WithPayload(Newtonsoft.Json.JsonConvert.SerializeObject(new { tenantMark = "geek", deviceMark = device, data = new { speed = 7 } }))
                    .Build(), timeout.Token);
            while (!await db.Queryable<EdgeRealtimeDeviceSnapshotEntity>().AnyAsync(x => x.DeviceCode == "allowed" && x.SourceKind == "Mqtt"))
                await Task.Delay(50, timeout.Token);
            Check(!await db.Queryable<EdgeRealtimeDeviceSnapshotEntity>().AnyAsync(x => x.DeviceCode == "blocked"), "loopback MQTT subscription and allowlist");
        }
        finally { await worker.StopAsync(default); await broker.StopAsync(); }
    }

    static void Check(bool ok, string label)
    {
        if (!ok) throw new Exception(label);
        Console.WriteLine("PASS " + label);
    }
}
