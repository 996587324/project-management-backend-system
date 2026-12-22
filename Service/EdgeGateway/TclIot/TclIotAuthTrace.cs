using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Service;

// 仅接收固定阶段、枚举和数值，禁止传入异常原文、URL、表单、请求头或响应正文。
internal sealed class TclIotAuthTrace : IDisposable
{
    private static readonly AsyncLocal<TclIotAuthTrace?> Slot = new();
    private static readonly object Gate = new();
    private static readonly string DirectoryPath = Path.Combine(AppContext.BaseDirectory, "logs", "tcl-iot");
    private static DateTime cleaned;
    private readonly TclIotAuthTrace? previous = Slot.Value;
    private readonly Stopwatch timer = Stopwatch.StartNew();
    private readonly ILogger? logger;
    private readonly int connection;
    private bool warned;
    public static TclIotAuthTrace? Current => Slot.Value;
    public string Id { get; } = Guid.NewGuid().ToString("N")[..12];

    public TclIotAuthTrace(int connection, ILogger? logger)
    {
        this.connection = connection;
        this.logger = logger;
        Slot.Value = this;
    }

    public void Write(string detail)
    {
        var now = DateTimeOffset.Now;
        var line = $"{now:O} connection={connection} trace={Id} +{timer.ElapsedMilliseconds}ms {detail}";
        lock (Gate)
        {
            try
            {
                Directory.CreateDirectory(DirectoryPath);
                File.AppendAllText(Path.Combine(DirectoryPath, $"auth-{now:yyyyMMdd}.log"), line + Environment.NewLine);
                if (cleaned == now.Date) return;
                cleaned = now.Date;
                foreach (var file in Directory.EnumerateFiles(DirectoryPath, "auth-????????.log"))
                    if (DateTime.TryParseExact(Path.GetFileNameWithoutExtension(file)[5..], "yyyyMMdd",
                        System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var date)
                        && date < now.Date.AddDays(-6)) File.Delete(file);
            }
            catch (Exception ex)
            {
                if (warned) return;
                warned = true;
                logger?.LogWarning("TCL IoT 认证日志写入或清理失败 {Type}，请检查 logs/tcl-iot 权限", ex.GetType().Name);
            }
        }
    }

    public void Dispose() => Slot.Value = previous;
}
