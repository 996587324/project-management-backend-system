using System.Net;
using System.Text;
using Interface;
using Microsoft.AspNetCore.DataProtection;
using Model.EdgeGateway;
using Service;
using SqlSugar;
using System.Text.Json;

internal static class AuthenticationChecks
{
    public static async Task RunAsync(SqlSugarScope scope, IDataProtectionProvider protection)
    {
        using var db = scope.GetConnection("calmadmin").CopyNew();
        using var handler = new AuthHandler();
        using var http = new HttpClient(handler);
        var login = new LoginProvider();
        var service = new TclIotService(scope, protection, new TclIotClient(http), login);
        await RejectAsync<ArgumentException>(() => service.SaveConnectionAsync(new() { Name = "missing", Enabled = true, AutoRenew = true }), "automatic renewal requires account and password");
        var id = await service.SaveConnectionAsync(new()
        {
            Name = "auto", AutoRenew = true, Enabled = true, LoginUser = "account", LoginPassword = "secret-password", RefreshIntervalMinutes = 90
        });
        var row = await db.Queryable<TclIotConnection>().InSingleAsync(id);
        Check(row.LastRefreshAtUtc == null && row.RefreshLeaseUntilUtc == null && row.NextRefreshAtUtc != null,
            "automatic mode bootstraps without manual token and persists unset times as null");
        var output = JsonSerializer.Serialize(await service.ConnectionsAsync());
        Check(row.ProtectedPassword != "secret-password" && !output.Contains("secret-password") && !output.Contains("ProtectedPassword") && !output.Contains(row.ProtectedPassword!), "password encrypted and excluded from responses");
        Check((await service.RefreshDueAsync()).Contains(id), "enabled automatic connection scheduled independently of devices");
        await service.RefreshAuthenticationAsync(id, false, default);
        row = await db.Queryable<TclIotConnection>().InSingleAsync(id);
        Check(login.Calls == 1 && row.RefreshStatus == "Success" && row.Version == 2 && row.NextRefreshAtUtc > DateTime.UtcNow.AddMinutes(89) && row.RefreshLeaseOwner == null,
            "scheduled login replaces token, advances schedule and releases lease");
        var deviceId = await service.SaveDeviceAsync(new() { ConnectionId = id, Name = "auto-device", TenantMark = "geek", ModelMark = "model", DeviceMark = "auto-device", PlatformDeviceId = "123" });
        var device = await service.DeviceAsync(deviceId);
        await service.SaveParametersAsync(deviceId, new() { Version = device.Version, Parameters = [new() { ParamMark = "p", DisplayName = "p", Enabled = true }] });
        device = await service.DeviceAsync(deviceId);
        await service.SaveDeviceAsync(new() { Id = deviceId, Version = device.Version, ConnectionId = id, Name = device.Name, TenantMark = device.TenantMark, ModelMark = device.ModelMark, DeviceMark = device.DeviceMark, PlatformDeviceId = device.PlatformDeviceId, Enabled = true });
        handler.Expired = true;
        await RejectAsync<InvalidOperationException>(() => service.PollAsync(deviceId, true, default), "expired data request is rejected");
        Check((await service.RefreshDueAsync()).Contains(id) && (await db.Queryable<TclIotConnection>().InSingleAsync(id)).AuthStatus == "Expired", "first authentication failure expedites shared renewal");
        handler.Expired = false;
        await service.RefreshAuthenticationAsync(id, false, default);
        row = await db.Queryable<TclIotConnection>().InSingleAsync(id);
        Check(row.AuthStatus == "Valid" && (await service.DueAsync(64)).Contains(deviceId), "new token validated and enabled devices resume immediately");
        await service.PollAsync(deviceId, false, default);
        Check((await service.RecentAsync(deviceId)).Count == 1, "collection resumes automatically after renewed token");
        var encrypted = row.ProtectedPassword;
        await service.SaveConnectionAsync(new() { Id = id, Version = row.Version, Name = row.Name, Enabled = true });
        row = await db.Queryable<TclIotConnection>().InSingleAsync(id);
        Check(row.AutoRenew == true && row.ProtectedPassword == encrypted, "legacy callers and blank credentials preserve automatic configuration");
        await RejectAsync<ArgumentException>(() => service.SaveConnectionAsync(new() { Id = id, Version = row.Version, Name = row.Name, Enabled = true, LoginUser = "different" }), "changing account requires new password");

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        login.Before = async () => { entered.SetResult(); await release.Task; };
        var first = service.RefreshAuthenticationAsync(id, true, default);
        await entered.Task;
        var calls = login.Calls;
        await RejectAsync<InvalidOperationException>(() => service.RefreshAuthenticationAsync(id, true, default), "concurrent refreshes share database lease");
        Check(calls == login.Calls, "other devices cannot trigger duplicate login");
        // 在登录过程中保存新配置，旧登录结果必须被丢弃。
        row = await db.Queryable<TclIotConnection>().InSingleAsync(id);
        var oldToken = row.ProtectedToken;
        var lastRefresh = row.LastRefreshAtUtc;
        await service.SaveConnectionAsync(new() { Id = id, Version = row.Version, Name = "changed", Enabled = true });
        release.SetResult();
        await first;
        row = await db.Queryable<TclIotConnection>().InSingleAsync(id);
        Check(row.ProtectedToken == oldToken && row.LastRefreshAtUtc == lastRefresh && row.RefreshStatus == "Pending" && row.RefreshLeaseOwner == null,
            "configuration version fences in-flight login and releases old lease");
        login.Before = null;
        login.Interaction = true;
        await service.RefreshAuthenticationAsync(id, true, default);
        row = await db.Queryable<TclIotConnection>().InSingleAsync(id);
        Check(row.RefreshStatus == "NeedsInteraction" && row.NextRefreshAtUtc == null && row.ProtectedToken == oldToken && row.AuthStatus == "Valid" && !(await service.RefreshDueAsync()).Contains(id),
            "MFA or rejected login pauses automatic attempts and preserves valid token");
        handler.Expired = true;
        await RejectAsync<InvalidOperationException>(() => service.PollAsync(deviceId, true, default), "old token expiry handled while manual intervention required");
        Check(!(await service.RefreshDueAsync()).Contains(id), "other expired devices cannot reset manual intervention state");
        handler.Expired = false;
        login.Interaction = false;
        login.Fail = true;
        await service.RequestRefreshAsync(id);
        await service.RefreshAuthenticationAsync(id, false, default);
        row = await db.Queryable<TclIotConnection>().InSingleAsync(id);
        Check(row.RefreshStatus == "Retry" && row.NextRefreshAtUtc > DateTime.UtcNow.AddMinutes(4) && row.ProtectedToken == oldToken && !row.RefreshError!.Contains("secret-password"),
            "transient failures back off five minutes and redact raw exceptions");
        var logFolder = Path.Combine(AppContext.BaseDirectory, "logs", "tcl-iot");
        var traceId = System.Text.RegularExpressions.Regex.Match(row.RefreshError!, "追踪号 ([0-9a-f]{12})").Groups[1].Value;
        var diagnostics = Directory.GetFiles(logFolder, "auth-*.log").SelectMany(File.ReadLines)
            .Where(line => line.Contains("trace=" + traceId)).ToArray();
        Check(traceId.Length == 12 && diagnostics.Any(line => line.Contains("HttpRequestException")) &&
            diagnostics.Any(line => line.Contains("Retry")) && diagnostics.All(line => !line.Contains("secret-password")),
            "auth log correlates UI failure without password or raw exception");
        login.Fail = false;
        await db.Updateable<TclIotConnection>().SetColumns(x => new TclIotConnection { NextRefreshAtUtc = DateTime.UtcNow.AddSeconds(-1), RefreshLeaseOwner = "dead-process", RefreshLeaseUntilUtc = DateTime.UtcNow.AddSeconds(-1) }).Where(x => x.Id == id).ExecuteCommandAsync();
        await service.RefreshAuthenticationAsync(id, false, default);
        row = await db.Queryable<TclIotConnection>().InSingleAsync(id);
        Check(row.RefreshStatus == "Success" && row.RefreshLeaseOwner == null, "expired process lease recovered after restart");

        handler.Expired = true;
        await service.RefreshAuthenticationAsync(id, true, default);
        row = await db.Queryable<TclIotConnection>().InSingleAsync(id);
        Check(row.RefreshStatus == "NeedsInteraction" && row.NextRefreshAtUtc == null, "invalid newly acquired token does not cause login loop");

        var classify = typeof(TclIotBrowserLoginProvider).GetMethod("DescribeStartupError",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        foreach (var (error, expected) in new[] { ("Chromium distribution msedge is not found", "未找到浏览器"),
            ("spawn EPERM", "启动被拒绝"), ("mkdtemp EACCES", "临时配置目录"), ("process did exit: exitCode=123", "123") })
        {
            var detail = (string)classify.Invoke(null, [new Exception(error + " secret-password")])!;
            Check(detail.Contains(expected) && !detail.Contains("secret-password"), "safe Edge startup detail " + expected);
        }
        // 真实运行时驱动冒烟：仅启动本机 Edge，不登录或访问外部设备平台。
        using var playwright = await Microsoft.Playwright.Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new() { Channel = Environment.GetEnvironmentVariable("TCL_IOT_TEST_CHANNEL") ?? "msedge", Headless = true });
        var page = await browser.NewPageAsync();
        await page.SetContentAsync("<title>TCL authentication runtime</title>");
        Check(await page.TitleAsync() == "TCL authentication runtime", "Playwright runtime can launch selected browser");
        foreach (var scenario in new[] { "existing", "direct", "blocked-legacy" })
        {
            var traceType = typeof(TclIotService).Assembly.GetType("Service.TclIotAuthTrace")!;
            using var trace = (IDisposable)Activator.CreateInstance(traceType, id, null)!;
            var browserTraceId = (string)traceType.GetProperty("Id")!.GetValue(trace)!;
            await using var context = await browser.NewContextAsync();
            var visits = 0;
            var submits = 0;
            var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await context.RouteAsync("**/*", async route =>
            {
                var url = route.Request.Url;
                if (url == "https://gz-iot.tcl.com/poros-igeek/overview")
                {
                    visits++;
                    if (visits == 1 && scenario != "existing")
                        await route.FulfillAsync(new() { ContentType = "text/html; charset=utf-8", Body = "<script>location='https://login.tcl.com/siam/login?service=secret-query'</script>" });
                    else
                        await route.FulfillAsync(new() { ContentType = "text/html; charset=utf-8", Body = "<script>document.cookie='ns_iot_access_token=local-test; path=/'</script>" });
                }
                else if (url == "https://login.tcl.com/siam/login?service=secret-query")
                    await route.FulfillAsync(new() { ContentType = "text/html; charset=utf-8", Body = "<input id=username><input id=selfpwd type=password><button onclick=\"location='/submit'\">登录</button>" });
                else if (url == "https://login.tcl.com/submit")
                {
                    submits++;
                    var target = scenario == "direct" ? "https://gz-iot.tcl.com/poros-igeek/overview" : "https://prdiot.tcl.com/";
                    await route.FulfillAsync(new() { ContentType = "text/html; charset=utf-8", Body = $"<script>location='{target}'</script>" });
                }
                else if (url == "https://prdiot.tcl.com/")
                {
                    await pending.Task;
                    await route.AbortAsync();
                }
                else await route.AbortAsync();
            });
            try
            {
                var method = typeof(TclIotBrowserLoginProvider).GetMethod("AuthenticateAsync",
                    System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
                var task = (Task<TclIotLoginResult>)method.Invoke(null,
                    [context, "mock", "mock", (Action<string>)Console.WriteLine, CancellationToken.None])!;
                var result = await task.WaitAsync(TimeSpan.FromSeconds(12));
                Check(result.Token == "local-test" && visits == (scenario == "existing" ? 1 : 2) &&
                    submits == (scenario == "existing" ? 0 : 1), "Browser login flow " + scenario);
            }
            finally { pending.TrySetResult(); }
            var browserLog = Directory.GetFiles(logFolder, "auth-*.log").SelectMany(File.ReadLines)
                .Where(line => line.Contains("trace=" + browserTraceId)).ToArray();
            Check(browserLog.Any(line => line.Contains("gz-iot.tcl.com/poros-igeek/overview document HTTP 200")) &&
                (scenario != "blocked-legacy" || browserLog.Any(line => line.Contains("prdiot.tcl.com"))) &&
                browserLog.All(line => !line.Contains("secret-query") && !line.Contains("local-test")),
                "redacted browser navigation log " + scenario);
        }
    }

    private static void Check(bool ok, string message) { if (!ok) throw new Exception(message); Console.WriteLine("PASS " + message); }
    private static async Task RejectAsync<T>(Func<Task> action, string message) where T : Exception
    {
        try { await action(); } catch (T) { Check(true, message); return; }
        throw new Exception(message);
    }
    private sealed class LoginProvider : ITclIotLoginProvider
    {
        public int Calls { get; private set; }
        public bool Interaction { get; set; }
        public bool Fail { get; set; }
        public Func<Task>? Before { get; set; }
        public async Task<TclIotLoginResult> LoginAsync(string userName, string password, CancellationToken cancellationToken)
        {
            Calls++;
            if (userName != "account" || password != "secret-password") throw new Exception("invalid test credentials");
            if (Before != null) await Before();
            if (Fail) throw new HttpRequestException("sensitive secret-password must never appear in response");
            return Interaction ? new() { NeedsInteraction = true } : new() { Token = "renewed-test-token" };
        }
    }
    private sealed class AuthHandler : HttpMessageHandler
    {
        public bool Expired { get; set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Headers.Authorization?.Parameter != "renewed-test-token") throw new Exception("renewed credential missing");
            var body = Expired ? "{\"code\":401}" : request.Method == HttpMethod.Get ? "{\"code\":0,\"data\":{\"records\":[],\"total\":1}}" :
                "{\"code\":0,\"data\":{\"tenantMark\":\"geek\",\"deviceMark\":\"auto-device\",\"deviceModelMark\":\"model\",\"deviceParams\":[{\"paramMark\":\"p\",\"paramValue\":\"ready\"}]}}";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }
}
