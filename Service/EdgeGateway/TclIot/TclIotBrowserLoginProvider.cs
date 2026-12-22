using Interface;
using Microsoft.Playwright;
using Model.EdgeGateway;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Configuration;
using System.Diagnostics;

namespace Service;

/// <summary>按 SIAM 正常登录与平台落地流程获取 cookie，不保存浏览器资料、截图或密码日志。</summary>
public sealed class TclIotBrowserLoginProvider(ILogger<TclIotBrowserLoginProvider>? logger = null, IConfiguration? configuration = null) : ITclIotLoginProvider
{
    private const string OverviewUrl = TclIotClient.Origin + "/poros-igeek/overview";

    private static bool IsLoginPage(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
        uri.GetLeftPart(UriPartial.Authority) == "https://login.tcl.com" && uri.AbsolutePath == "/siam/login";

    public Task<TclIotLoginResult> LoginAsync(string userName, string password, CancellationToken cancellationToken) =>
        RunBrowserAsync(userName, password, cancellationToken, null);

    // 与定时续签共用启动代码，不读取账号、访问平台或连接数据库。
    public async Task<bool> CheckBrowserAsync(Action<string> output)
    {
        try
        {
            await RunBrowserAsync("", "", CancellationToken.None, output);
            output("通过，浏览器能启动并创建页面");
            return true;
        }
        catch (LoginStageException e)
        {
            output(e.Message);
            return false;
        }
    }

    private async Task<TclIotLoginResult> RunBrowserAsync(string userName, string password,
        CancellationToken cancellationToken, Action<string>? diagnostic)
    {
        var stage = "启动 Playwright 驱动";
        var trace = TclIotAuthTrace.Current;
        void Report(string detail)
        {
            trace?.Write(detail);
            diagnostic?.Invoke(detail);
        }
        Report(stage);
        var timer = Stopwatch.StartNew();
        void Stage(string value)
        {
            stage = value;
            Report(stage);
            logger?.LogInformation("TCL IoT 登录阶段 {Stage}，累计 {Elapsed} ms", stage, timer.ElapsedMilliseconds);
        }
        try
        {
            using var playwright = await Playwright.CreateAsync();
            Stage("检查浏览器临时目录");
            using (var probe = new FileStream(Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()),
                FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose))
                probe.WriteByte(0);

            Stage("定位登录浏览器");
            var (name, options) = BrowserOptions(Report);
            Stage("启动 " + name);
            await using var browser = await playwright.Chromium.LaunchAsync(options);
            Report($"{name} 版本 {browser.Version}");
            using var registration = cancellationToken.Register(() => _ = CloseAsync(browser));
            Stage("创建浏览器独立会话");
            await using var context = await browser.NewContextAsync();
            Stage("创建浏览器页面");
            if (diagnostic != null)
            {
                var page = await context.NewPageAsync();
                await page.SetContentAsync("<title>TCL IoT</title>");
                if (await page.TitleAsync() != "TCL IoT") throw new LoginStageException("浏览器页面自检失败");
                return new();
            }
            return await AuthenticateAsync(context, userName, password, Stage, cancellationToken);
        }
        catch (LoginStageException ex)
        {
            Report(ex.Message);
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Report($"{stage} 异常类型 {ex.GetType().Name}");
            cancellationToken.ThrowIfCancellationRequested();
            // 异常可能包含请求参数和表单值，仅允许输出预定义阶段和错误分类。
            if (stage is "启动 Google Chrome" or "启动 Microsoft Edge" or "定位登录浏览器" or "检查浏览器临时目录" or "创建浏览器独立会话" or "创建浏览器页面" or "启动 Playwright 驱动")
            {
                var detail = DescribeStartupError(ex);
                Report(detail);
                throw new LoginStageException(stage + "失败，" + detail);
            }
            var reason = ex switch
            {
                TimeoutException => "超时",
                _ when ex.Message.Contains("ERR_CERT_") => "证书验证失败",
                _ when ex.Message.Contains("ERR_NAME_NOT_RESOLVED") => "域名解析失败",
                _ when ex.Message.Contains("ERR_CONNECTION_TIMED_OUT") => "连接超时",
                _ when ex.Message.Contains("ERR_CONNECTION_") => "网络连接失败",
                _ => "失败"
            };
            throw new LoginStageException(stage + reason);
        }
    }

    private (string Name, BrowserTypeLaunchOptions Options) BrowserOptions(Action<string> report)
    {
        var mode = configuration?["TclIot:Browser"]?.Trim().ToLowerInvariant();
        var edgePath = configuration?["TclIot:EdgeExecutablePath"]?.Trim();
        var chromePath = configuration?["TclIot:ChromeExecutablePath"]?.Trim();
        var automatic = mode is null or "" or "auto";
        if (!automatic && mode is not ("chrome" or "edge" or "msedge"))
            throw new LoginStageException("TclIot:Browser 仅支持 auto、chrome 或 edge");

        // 显式路径优先，已有 Edge 部署继续使用原路径。自动选择只发生在提交凭证前。
        var chrome = mode == "chrome" || (automatic && (!string.IsNullOrEmpty(chromePath) ||
            (string.IsNullOrEmpty(edgePath) && ChromeInstalled())));
        var name = chrome ? "Google Chrome" : "Microsoft Edge";
        var path = chrome ? chromePath : edgePath;
        var options = new BrowserTypeLaunchOptions { Headless = true, Timeout = 20000 };
        if (!string.IsNullOrEmpty(path))
        {
            var file = chrome ? "chrome.exe" : "msedge.exe";
            if (!Path.IsPathFullyQualified(path) || !File.Exists(path) ||
                (OperatingSystem.IsWindows() && !Path.GetFileName(path).Equals(file, StringComparison.OrdinalIgnoreCase)))
                throw new LoginStageException($"{name} 路径无效或当前服务账号无法访问");
            options.ExecutablePath = path;
            report($"使用指定的 {name} 可执行文件");
        }
        else
        {
            options.Channel = chrome ? "chrome" : "msedge";
            report($"使用 {name} 通道");
        }
        return (name, options);

        bool ChromeInstalled()
        {
            if (!OperatingSystem.IsWindows()) return false;
            foreach (var folder in new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86,
                Environment.SpecialFolder.LocalApplicationData })
            {
                var root = Environment.GetFolderPath(folder);
                if (root.Length > 0 && File.Exists(Path.Combine(root, "Google", "Chrome", "Application", "chrome.exe")))
                {
                    report($"检测到 Chrome 安装位置 {folder}");
                    return true;
                }
            }
            report("未检测到标准路径下的 Chrome，使用 Edge");
            return false;
        }
    }

    private static string DescribeStartupError(Exception error)
    {
        var text = error.Message;
        bool Has(string value) => text.Contains(value, StringComparison.OrdinalIgnoreCase);
        var reason = error switch
        {
            TimeoutException => "启动超时",
            _ when Has("distribution") && Has("not found") || Has("executable doesn't exist") || Has("executable not found")
                => "未找到浏览器，请检查 Chrome 或 Edge 是否已安装且服务账号可见",
            _ when Has("ENOSPC") => "临时目录磁盘空间不足",
            _ when Has("EMFILE") => "打开的文件数量过多",
            _ when Has("mkdtemp") || Has("user data directory") => "无法创建浏览器临时配置目录，请检查 TEMP 权限和空间",
            UnauthorizedAccessException => "访问被拒绝，请检查服务账号权限",
            _ when Has("EACCES") || Has("EPERM") || Has("access is denied") || Has("access denied") || Has("拒绝访问")
                => "启动被拒绝，请检查服务账号权限和应用程序控制策略",
            _ when Has("ENOENT") || error is FileNotFoundException or DirectoryNotFoundException => "文件或目录不存在，请检查安装位置",
            _ when Has("remote debugging") => "远程调试通道不可用，请检查浏览器管理策略",
            _ when Has("Target page, context or browser has been closed") || Has("process did exit") || Has("browser closed")
                => "浏览器进程提前退出，请查 Windows 应用程序事件日志",
            _ => "请检查 Windows 应用程序事件日志及服务账号权限"
        };
        var code = System.Text.RegularExpressions.Regex.Match(text,
            @"\b(?:exitCode|errno|win32 error)[=: ]+(-?\d{1,11})\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return code.Success ? $"{reason}（进程或系统代码 {code.Groups[1].Value}）" : reason;
    }

    internal sealed class LoginStageException(string message) : Exception(message);

    private static async Task<TclIotLoginResult> AuthenticateAsync(IBrowserContext context, string userName,
        string password, Action<string> stage, CancellationToken cancellationToken)
    {
        var trace = TclIotAuthTrace.Current;
        if (trace != null)
        {
            context.Request += (_, request) =>
            {
                if (request.IsNavigationRequest) trace.Write("导航请求 " + SafeTarget(request.Url));
            };
            context.Response += (_, response) =>
            {
                if (response.Request.IsNavigationRequest || response.Status >= 400 && response.Request.ResourceType is "fetch" or "xhr" or "script")
                    trace.Write($"{SafeTarget(response.Url)} {response.Request.ResourceType} HTTP {response.Status}");
            };
            context.RequestFailed += (_, request) =>
            {
                if (!request.IsNavigationRequest && request.ResourceType is not ("fetch" or "xhr" or "script")) return;
                var error = request.Failure ?? "";
                var code = System.Text.RegularExpressions.Regex.Match(error, @"^net::ERR_[A-Z0-9_]{1,64}").Value;
                trace.Write($"{SafeTarget(request.Url)} {request.ResourceType} 网络失败 {(code.Length == 0 ? "未知" : code)}");
            };
        }
        var page = await context.NewPageAsync();
        page.SetDefaultTimeout(15000);
        stage("访问广州总览页 gz-iot.tcl.com");
        await page.GotoAsync(OverviewUrl, new() { WaitUntil = WaitUntilState.Commit, Timeout = 25000 });
        stage("等待广州令牌或 SIAM 登录页 login.tcl.com");
        for (var i = 0; i < 60; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var existing = await ReadTokenAsync(context);
            if (existing != null) return existing;
            if (IsLoginPage(page.Url)) break;
            await Task.Delay(500, cancellationToken);
        }
        if (!IsLoginPage(page.Url))
        {
            trace?.Write("未进入登录页，当前页 " + SafeTarget(page.Url));
            throw new TimeoutException();
        }
        stage("加载 SIAM 登录表单");
        await page.Locator("#username").WaitForAsync();
        if (!IsLoginPage(page.Url)) throw new InvalidOperationException();
        await page.Locator("#username").FillAsync(userName);
        await page.Locator("#selfpwd").FillAsync(password);
        await page.Locator("#selfpwd").BlurAsync();

        // 旧回调可能连 TCP 都无法建立，此时不会触发 FrameNavigated。
        // 只观察主文档请求，不主动访问旧域名，不记录回调查询参数。
        var legacyRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        page.Request += (_, request) =>
        {
            if (request.IsNavigationRequest && request.ResourceType == "document" &&
                Uri.TryCreate(request.Url, UriKind.Absolute, out var uri) &&
                uri.GetLeftPart(UriPartial.Authority) == "https://prdiot.tcl.com" && request.Frame == page.MainFrame)
                legacyRequested.TrySetResult();
        };
        stage("提交 SIAM 登录");
        await page.GetByRole(AriaRole.Button, new() { Name = "登录", Exact = true }).ClickAsync(new() { NoWaitAfter = true });
        stage("等待登录回调及广州令牌");
        IPage? recovery = null;
        for (var attempt = 0; attempt < 60; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var result = await ReadTokenAsync(context);
            if (result != null) return result;
            if (recovery == null && legacyRequested.Task.IsCompleted)
            {
                // 在同一会话的新标签页重新进入广州，原回调继续运行，不重复提交密码。
                stage("检测到 prdiot 回调，重新访问广州总览页");
                recovery = await context.NewPageAsync();
                await recovery.GotoAsync(OverviewUrl, new() { WaitUntil = WaitUntilState.Commit, Timeout = 15000 });
            }
            await Task.Delay(500, cancellationToken);
        }
        trace?.Write("未取得令牌，当前页 " + SafeTarget(page.Url) +
            (recovery == null ? "" : "，恢复页 " + SafeTarget(recovery.Url)));
        if (recovery != null)
            return new() { NeedsInteraction = true, Message = "检测到 prdiot.tcl.com 回调，重新打开广州总览页仍未获得令牌，请检查回调网络和平台准入" };
        return new() { NeedsInteraction = true, Message = IsLoginPage(page.Url)
            ? "SIAM 登录未完成，请核对账号密码、验证码或 MFA"
            : "平台落地未获得访问令牌，请确认账号准入和登录流程" };
    }

    private static string SafeTarget(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return "未知页面";
        var host = uri.Host;
        if (host is not ("gz-iot.tcl.com" or "login.tcl.com" or "prdiot.tcl.com")) return "其他站点";
        return uri.AbsolutePath is "/poros-igeek/overview" or "/auth/login" or "/siam/login" or "/"
            ? host + uri.AbsolutePath : host;
    }

    private static async Task<TclIotLoginResult?> ReadTokenAsync(IBrowserContext context)
    {
        var cookies = await context.CookiesAsync(new[] { TclIotClient.Origin });
        var cookie = cookies.FirstOrDefault(x => x.Name == "ns_iot_access_token");
        return string.IsNullOrWhiteSpace(cookie?.Value) ? null : new() { Token = cookie.Value };
    }

    private static async Task CloseAsync(IBrowser browser)
    {
        try { await browser.CloseAsync(); } catch { }
    }
}
