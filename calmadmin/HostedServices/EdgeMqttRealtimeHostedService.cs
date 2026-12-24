using Interface;
using Model.EdgeGateway;
using Newtonsoft.Json;
using Service;

namespace calmadmin.HostedServices;

// 只为明确指定的上行主题订阅，原 B 系统 MQTT 转发以及 WebSocket 队列保持独立。
public sealed class EdgeMqttRealtimeHostedService(IConfiguration configuration, IServiceScopeFactory scopes,
    ILogger<MqttSourceAdapter> mqttLogger, ILogger<EdgeMqttRealtimeHostedService> logger) : BackgroundService
{
    public sealed class Input : SourceOptions
    {
        public string TenantMark { get; set; } = "";
        public string[] DeviceMarks { get; set; } = [];
    }

    protected override Task ExecuteAsync(CancellationToken token)
    {
        var inputs = configuration.GetSection("EdgeGateway:RealtimeMqtt").Get<Input[]>() ?? [];
        return Task.WhenAll(inputs.Where(x => x.Enabled).Select(x => RunAsync(x, token)));
    }

    private async Task RunAsync(Input input, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(input.TenantMark) || input.DeviceMarks.Length == 0 ||
            string.IsNullOrWhiteSpace(input.Topic) || string.IsNullOrWhiteSpace(input.Endpoint) ||
            !Uri.TryCreate(input.Endpoint.Contains("://") ? input.Endpoint : "mqtt://" + input.Endpoint, UriKind.Absolute, out var uri) ||
            uri.Scheme != "mqtt" || string.IsNullOrWhiteSpace(uri.Host) || uri.UserInfo.Length > 0)
        {
            logger.LogWarning("MQTT 生产监控来源 {Id} 租户、设备白名单、mqtt:// 地址或主题无效，未启动", input.Id);
            return;
        }
        var allowed = input.DeviceMarks.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var adapter = new MqttSourceAdapter(mqttLogger);
        await adapter.RunAsync(input, async (envelope, ct) =>
        {
            try
            {
                if (envelope.RawPayload.Length > 1024 * 1024) return;
                var message = JsonConvert.DeserializeObject<EdgeRealtimeDataReceiveDto>(envelope.RawPayload);
                if (message == null || message.TenantMark != input.TenantMark ||
                    message.DeviceMark == null || !allowed.Contains(message.DeviceMark)) return;
                using var scope = scopes.CreateScope();
                if (await scope.ServiceProvider.GetRequiredService<IEdgeGatewayFeatureService>().IsEnabledAsync())
                    await scope.ServiceProvider.GetRequiredService<EdgeRealtimeDataService>().ReceiveMqttAsync(message, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning("MQTT 生产监控来源 {Id} 消息未接收，异常类型 {Type}", input.Id, ex.GetType().Name);
            }
        }, token);
    }
}
