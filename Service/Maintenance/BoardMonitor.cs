using Model.SystemApplications;

namespace Service;

public record BoardBeat(Guid Id, string Kind, string Line, string Health, bool Editing, Guid? Ack);
public sealed class BoardMonitor(TimeProvider clock)
{
    private sealed record Screen(BoardBeat Beat, string User, DateTime Seen, Guid? Command, DateTime? Sent, DateTime? Completed);
    private readonly Dictionary<(string App, Guid Id), Screen> screens = new();
    private readonly object gate = new();
    private DateTime Now => clock.GetUtcNow().UtcDateTime;
    private void Prune(DateTime now)
    {
        foreach (var key in screens.Where(p => p.Value.Seen < now.AddHours(-24)).Select(p => p.Key).ToArray())
            screens.Remove(key);
    }

    public Guid? Beat(ApplicationAccessContext access, BoardBeat beat)
    {
        if (beat.Id == Guid.Empty || beat.Line == null || beat.Line.Length > 100 ||
            beat.Health is not ("ok" or "error" or "stale" or "waiting"))
            throw new ArgumentException("无效的看板心跳");
        var allowed = beat.Kind switch
        {
            "process" => access.HasPermission("ProcessBoard") || access.HasPermission("ProcessBoardConfig"),
            "device" => access.HasPermission("ProductionDashboardDeviceCards") || access.HasPermission("ProductionDashboardDeviceCardConfig"),
            _ => false
        };
        if (!allowed) throw new UnauthorizedAccessException("缺少看板权限");
        lock (gate)
        {
            var now = Now;
            Prune(now);
            var key = (access.AppCode, beat.Id);
            if (!screens.TryGetValue(key, out var old))
            {
                if (screens.Count >= 5000) throw new InvalidOperationException("看板会话已满");
                old = new Screen(beat, access.UserId, now, null, null, null);
            }
            if (old.User != access.UserId || old.Beat.Kind != beat.Kind)
                throw new UnauthorizedAccessException("看板会话不匹配");
            var current = old with { Beat = beat, Seen = now };
            if (old.Command != null && old.Command == beat.Ack)
                current = current with { Command = null, Completed = now };
            screens[key] = current;
            return !beat.Editing && current.Sent >= now.AddMinutes(-1) ? current.Command : null;
        }
    }

    public object List(string app)
    {
        lock (gate)
        {
            var now = Now;
            Prune(now);
            return screens.Where(p => p.Key.App == app).Select(p => p.Value).OrderByDescending(s => s.Seen)
                .Select(s => new { s.Beat.Id, s.Beat.Kind, s.Beat.Line, s.Beat.Health, s.Beat.Editing,
                    s.Seen, s.Completed, Online = s.Seen >= now.AddSeconds(-60),
                    Status = s.Command != null ? (s.Sent >= now.AddMinutes(-1) ? "等待响应" : "已超时") :
                        s.Completed.HasValue ? "已刷新" : "—" }).ToArray();
        }
    }

    public void Refresh(string app, Guid id)
    {
        lock (gate)
        {
            var now = Now;
            if (!screens.TryGetValue((app,id), out var s) || s.Seen < now.AddSeconds(-60))
                throw new ArgumentException("看板已离线");
            if (s.Beat.Editing || s.Command != null && s.Sent >= now.AddMinutes(-1))
                throw new ArgumentException("正在编辑或已有刷新请求");
            screens[(app,id)] = s with { Command = Guid.NewGuid(), Sent = now, Completed = null };
        }
    }
}
