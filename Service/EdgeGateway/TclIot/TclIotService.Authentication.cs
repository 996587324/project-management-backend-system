using Microsoft.Extensions.Logging;
using Model.EdgeGateway;
using Microsoft.AspNetCore.DataProtection;

namespace Service;

public sealed partial class TclIotService
{
    public async Task RequestRefreshAsync(int id)
    {
        using var db = Db;
        var now = DateTime.UtcNow;
        var count = await db.Updateable<TclIotConnection>().SetColumns(x => new TclIotConnection
        { NextRefreshAtUtc = now, RefreshStatus = "Pending", RefreshError = null })
            .Where(x => x.Id == id && x.Enabled && x.AutoRenew == true &&
                (x.RefreshLeaseUntilUtc == null || x.RefreshLeaseUntilUtc <= now)).ExecuteCommandAsync();
        using var requestTrace = new TclIotAuthTrace(id, logger);
        requestTrace.Write(count == 1 ? "立即更新已排队" : "立即更新未排队，检查连接开关或租约");
        if (count != 1) throw new InvalidOperationException("连接未启用自动更新或正在更新，请检查配置与更新状态");
    }

    public async Task<List<int>> RefreshDueAsync()
    {
        using var db = Db;
        var now = DateTime.UtcNow;
        return await db.Queryable<TclIotConnection>().Where(x => x.Enabled && x.AutoRenew == true &&
            x.NextRefreshAtUtc != null && x.NextRefreshAtUtc <= now &&
            (x.RefreshLeaseUntilUtc == null || x.RefreshLeaseUntilUtc <= now))
            .OrderBy(x => x.NextRefreshAtUtc).Take(4).Select(x => x.Id).ToListAsync();
    }

    /// <summary>一个连接共享一次登录；跨进程租约、配置版本以及所有者共同约束提交。</summary>
    public async Task RefreshAuthenticationAsync(int id, bool manual, CancellationToken cancellationToken)
    {
        using var db = Db;
        var row = await db.Queryable<TclIotConnection>().InSingleAsync(id) ?? throw new ArgumentException("连接不存在");
        if (!row.Enabled || row.AutoRenew != true) throw new InvalidOperationException("请先启用连接并配置自动更新令牌");
        var now = DateTime.UtcNow;
        var owner = Guid.NewGuid().ToString("N");
        var leaseUntil = now.AddMinutes(3);
        using var trace = new TclIotAuthTrace(id, logger);
        trace.Write("开始认证更新，申请连接租约");
        var claimed = await db.Updateable<TclIotConnection>().SetColumns(x => new TclIotConnection
        { RefreshLeaseOwner = owner, RefreshLeaseUntilUtc = leaseUntil, RefreshStatus = "Refreshing", RefreshError = null })
            .Where(x => x.Id == id && x.Version == row.Version && x.Enabled && x.AutoRenew == true &&
                (x.RefreshLeaseUntilUtc == null || x.RefreshLeaseUntilUtc <= now) &&
                (manual == true || (x.NextRefreshAtUtc != null && x.NextRefreshAtUtc <= now))).ExecuteCommandAsync();
        if (claimed != 1)
        {
            trace.Write("未取得租约，跳过本次更新");
            if (manual) throw new InvalidOperationException("令牌正在更新或配置已变化，请稍后刷新查看");
            return;
        }
        var stage = "自动登录";
        try
        {
            if (string.IsNullOrWhiteSpace(row.LoginUser) || string.IsNullOrEmpty(row.ProtectedPassword))
            {
                await RefreshFailedAsync("NeedsCredentials", "请编辑连接补充平台账号密码", null);
                return;
            }
            trace.Write("检查已保存凭证");
            string password;
            try { password = PasswordProtector.Unprotect(row.ProtectedPassword); }
            catch
            {
                await RefreshFailedAsync("NeedsCredentials", "密码无法解密，请重新配置并检查服务器密钥持久化", null);
                return;
            }
            if (loginProvider == null) throw new InvalidOperationException("登录服务未配置");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromMinutes(2));
            trace.Write("开始浏览器登录");
            var result = await loginProvider.LoginAsync(row.LoginUser, password, timeout.Token);
            timeout.Token.ThrowIfCancellationRequested();
            if (result.NeedsInteraction)
            {
                var hint = loginProvider is TclIotBrowserLoginProvider && !string.IsNullOrWhiteSpace(result.Message)
                    ? result.Message : "登录未完成，请核对账号密码、验证码、MFA 或平台准入后手动重试";
                await RefreshFailedAsync("NeedsInteraction", hint, null);
                return;
            }
            stage = "读取广州平台令牌";
            var token = result.Token?.Trim();
            if (string.IsNullOrEmpty(token) || token.Length > 8192 || token.Any(char.IsWhiteSpace))
                throw new InvalidOperationException("未获得有效令牌");
            trace.Write("已取得令牌，查询验证设备");
            // 有设备配置时先用只读参数目录验证新令牌，防止失效 cookie 触发循环登录。
            var device = await db.Queryable<TclIotDevice>().FirstAsync(x => x.ConnectionId == id);
            if (device != null)
            {
                try
                {
                    stage = "验证设备参数访问权限";
                    trace.Write(stage);
                    await client.ReadAsync(token, device, "/api/ruban-device/deviceParam/list?limit=10&pageNo=1&deviceId=" +
                        Uri.EscapeDataString(device.PlatformDeviceId), null, timeout.Token);
                }
                catch (TclIotAuthenticationException)
                {
                    await RefreshFailedAsync("NeedsInteraction", "新登录凭证未通过平台验证，请检查账号准入后重试", null);
                    return;
                }
            }
            stage = "保存认证结果";
            trace.Write(stage);
            var completed = DateTime.UtcNow;
            var next = completed.AddMinutes(row.RefreshIntervalMinutes ?? 90);
            var protectedToken = Protector.Protect(token);
            var authStatus = device == null ? "NotTested" : "Valid";
            await db.Ado.BeginTranAsync();
            try
            {
                var updated = await db.Updateable<TclIotConnection>().SetColumns(x => new TclIotConnection
                {
                    ProtectedToken = protectedToken, AuthStatus = authStatus, Version = row.Version + 1,
                    RefreshStatus = "Success", RefreshError = null, LastRefreshAtUtc = completed, NextRefreshAtUtc = next
                }).Where(x => x.Id == id && x.Version == row.Version && x.RefreshLeaseOwner == owner &&
                    x.RefreshLeaseUntilUtc > completed && x.Enabled && x.AutoRenew == true).ExecuteCommandAsync();
                if (updated != 1) throw new InvalidOperationException("登录期间连接配置已变化，请重新尝试");
                await db.Updateable<TclIotDevice>().SetColumns(x => x.NextPollAtUtc == completed)
                    .Where(x => x.ConnectionId == id && x.Enabled).ExecuteCommandAsync();
                await db.Ado.CommitTranAsync();
                trace.Write("更新成功，认证状态 " + authStatus);
            }
            catch { await db.Ado.RollbackTranAsync(); throw; }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { trace.Write("服务取消认证"); throw; }
        catch (Exception ex)
        {
            trace.Write($"{stage} 异常类型 {ex.GetType().Name}" +
                (ex is HttpRequestException http ? $" {http.HttpRequestError}" : ""));
            var hint = ex switch
            {
                TclIotBrowserLoginProvider.LoginStageException => ex.Message,
                OperationCanceledException or TimeoutException => stage + "超时",
                _ => stage + "失败"
            };
            await RefreshFailedAsync("Retry", hint + "，5 分钟后重试", DateTime.UtcNow.AddMinutes(5));
        }
        finally
        {
            await db.Updateable<TclIotConnection>().SetColumns(x => new TclIotConnection
            { RefreshLeaseOwner = null, RefreshLeaseUntilUtc = null })
                .Where(x => x.Id == id && x.RefreshLeaseOwner == owner).ExecuteCommandAsync();
        }

        async Task RefreshFailedAsync(string status, string message, DateTime? next)
        {
            trace.Write($"{status} {message}");
            message += $"（追踪号 {trace.Id}）";
            logger?.LogWarning("TCL IoT 连接 {Id} 认证更新 {Status}，{Reason}", id, status, message);
            await db.Updateable<TclIotConnection>().SetColumns(x => new TclIotConnection
            { RefreshStatus = status, RefreshError = message, NextRefreshAtUtc = next })
                .Where(x => x.Id == id && x.Version == row.Version && x.RefreshLeaseOwner == owner).ExecuteCommandAsync();
        }
    }
}
