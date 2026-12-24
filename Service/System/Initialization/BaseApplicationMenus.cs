using Model.Menu;
using Model.SystemApplications;
using Newtonsoft.Json;
using SqlSugar;

namespace Service;

internal static class BaseApplicationMenus
{
    private static string Buttons(params (string Title, string Mark)[] items) =>
        JsonConvert.SerializeObject(items.Select(x => new { x.Title, AuthMark = x.Mark }));

    public static async Task SeedAsync(ISqlSugarClient db)
    {
        var result = await db.Ado.UseTranAsync(async () =>
        {
            // 与 MenuService.AddMenuAsync 共用事务锁。历史库的 1、101 等编号可能已分配给其他模块。
            await db.Ado.ExecuteCommandAsync("""
                DECLARE @r int;
                EXEC @r=sys.sp_getapplock @Resource='calmadmin:menu:create', @LockMode='Exclusive',
                    @LockOwner='Transaction', @LockTimeout=10000;
                IF @r < 0 THROW 51000, 'menu create lock timeout', 1;
                """);
            var rows = await db.Queryable<sys_menu>().ToListAsync();
            var used = rows.Select(x => x.MenuId).ToHashSet();
            var pending = new List<sys_menu>();
            var componentRoots = new Dictionary<string, string>();
            var next = 950_000_000;
            const StringComparison comparison = StringComparison.OrdinalIgnoreCase;

            sys_menu Ensure(sys_menu? parent, string name, string path, string title, string icon, int sort,
                bool keep = false, bool fixedTab = false, bool hidden = false, bool full = false,
                string roles = "", string buttons = "[]")
            {
                var parentId = parent?.MenuId ?? "0";
                // 管理员可以改父路由地址，Vue 组件目录仍按原模块定位。
                var component = parent == null ? "/index/index" : $"{componentRoots[parentId]}/{path}";
                // 保留已改名、移动、停用或单独调整过权限的菜单。
                var existing = rows.FirstOrDefault(x => string.Equals(x.MenuName, name, comparison))
                    ?? rows.FirstOrDefault(x => x.ParentId == parentId &&
                        (string.Equals(x.Path?.Trim('/'), path.Trim('/'), comparison) ||
                         (parent != null && string.Equals(x.Path?.TrimEnd('/'), $"{parent.Path?.TrimEnd('/')}/{path}", comparison))));
                if (existing != null)
                {
                    if (parent == null) componentRoots[existing.MenuId] = path;
                    return existing;
                }
                while (!used.Add(next.ToString())) next++;
                var row = new sys_menu
                {
                    MenuId = (next++).ToString(), ParentId = parentId, MenuName = name,
                    Path = path, Component = component, MetaTitle = title, MetaIcon = icon,
                    MetaKeepAlive = keep, MetaFixedTab = fixedTab, MetaIsHide = hidden,
                    MetaIsHideTab = hidden, MetaIsFullPage = full, MetaRoles = roles,
                    MetaAuthList = buttons, Sort = sort, Status = true, CreateTime = DateTime.Now
                };
                pending.Add(row);
                if (parent == null) componentRoots[row.MenuId] = path;
                return row;
            }

            var dashboard = Ensure(null, "Dashboard", "/dashboard", "menus.dashboard.title", "ri:pie-chart-line", 1);
            Ensure(dashboard, "Console", "console", "menus.dashboard.console", "ri:home-smile-2-line", 1, fixedTab: true);
            var system = Ensure(null, "System", "/system", "menus.system.title", "ri:user-3-line", 2);
            Ensure(system, "User", "user", "menus.system.user", "ri:user-line", 1, keep: true, roles: "R_SUPER,R_ADMIN");
            Ensure(system, "Role", "role", "menus.system.role", "ri:user-settings-line", 2, keep: true, roles: "R_SUPER");
            Ensure(system, "UserCenter", "user-center", "menus.system.userCenter", "ri:user-line", 3, keep: true, hidden: true);
            Ensure(system, "Menus", "menu", "menus.system.menu", "ri:menu-line", 4, keep: true, roles: "R_SUPER",
                buttons: Buttons(("新增","add"), ("编辑","edit"), ("删除","delete")));
            Ensure(system, "UserActivity", "user-activity", "用户行为日志", "ri:robot-2-line", 90, keep: true, roles: "R_SUPER,R_ADMIN");

            var resultRoot = Ensure(null, "Result", "/result", "menus.result.title", "ri:checkbox-circle-line", 3);
            Ensure(resultRoot, "ResultSuccess", "success", "menus.result.success", "ri:checkbox-circle-line", 1, keep: true);
            Ensure(resultRoot, "ResultFail", "fail", "menus.result.fail", "ri:close-circle-line", 2, keep: true);
            var errors = Ensure(null, "Exception", "/exception", "menus.exception.title", "ri:error-warning-line", 4);
            Ensure(errors, "403", "403", "menus.exception.forbidden", "", 1, keep: true, full: true);
            Ensure(errors, "404", "404", "menus.exception.notFound", "", 2, keep: true, full: true);
            Ensure(errors, "500", "500", "menus.exception.serverError", "", 3, keep: true, full: true);

            var projects = Ensure(null, "projectmanage", "/projectmanage", "menus.projectmanage.title", "ri:book-open-line", 1, keep: true);
            Ensure(projects, "ProjectFile", "file", "menus.projectmanage.file", "ri:file-line", 1, keep: true,
                buttons: Buttons(("上传文件","Upload"), ("在线预览","Preview"), ("下载文件","Download"), ("删除文件","Delete")));
            Ensure(projects, "ProjectLedger", "project", "menus.projectmanage.project", "ri:order-play-line", 1,
                buttons: Buttons(("新增项目","Create"), ("批量导入","Import"), ("下载模板","Template"),
                    ("编辑项目","Update"), ("变更状态","Status"), ("删除项目","Delete")));
            Ensure(projects, "TaskBoard", "task", "menus.projectmanage.task", "ri:contacts-line", 1,
                buttons: Buttons(("新增任务","Create"), ("编辑任务","Update"), ("变更状态","Status"), ("删除任务","Delete")));

            if (pending.Count == 0) return;
            await db.Insertable(pending).ExecuteCommandAsync();
            await db.Insertable(pending.Select(x => new SysApplicationMenuEntity
                { AppCode = "A", MenuId = x.MenuId }).ToArray()).ExecuteCommandAsync();
        });
        if (!result.IsSuccess) throw result.ErrorException ?? new InvalidOperationException("基础菜单初始化失败");
    }
}
