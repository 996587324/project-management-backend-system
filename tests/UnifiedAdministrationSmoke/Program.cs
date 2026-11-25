using System.Security.Claims;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;
using Model.Menu;
using Model.Other;
using Model.SystemApplications;
using Model.User;
using Service;
using SqlSugar;
var name="CodexUnifiedAdmin_"+Guid.NewGuid().ToString("N");var server=@"Server=(localdb)\MSSQLLocalDB;Integrated Security=true;Encrypt=false;Connect Timeout=15";
await using var master=new SqlConnection(new SqlConnectionStringBuilder(server){InitialCatalog="master"}.ConnectionString);await master.OpenAsync();await new SqlCommand($"CREATE DATABASE [{name}]",master).ExecuteNonQueryAsync();
try {
 using var scope=new SqlSugarScope(new ConnectionConfig{ConfigId="calmadmin",DbType=SqlSugar.DbType.SqlServer,InitKeyType=InitKeyType.Attribute,IsAutoCloseConnection=true,ConnectionString=new SqlConnectionStringBuilder(server){InitialCatalog=name}.ConnectionString});
 async Task Init()=>await new SystemDatabaseInitializer(scope,LoggerFactory.Create(_=>{}).CreateLogger<SystemDatabaseInitializer>()).InitializeAsync(default);
 await Init();var db=scope.GetConnectionScope("calmadmin");
 Check(db.DbMaintenance.IsAnyTable("SysApplicationGrantTemplate",false),"fresh template table created");
 await db.Insertable(new sys_menu{MenuId="987654",MenuName="System",Path="/system",ParentId="0",Component="/index/index",MetaTitle="旧系统管理",MetaRoles="R_ADMIN",MetaAuthList="[]",Status=true,CreateTime=DateTime.Now}).ExecuteCommandAsync();
 var bRoot=new SysApplicationMenuEntryEntity{AppCode="B",SourceMenuId="987654",PermissionKey="System",DefinitionJson=Newtonsoft.Json.JsonConvert.SerializeObject(await db.Queryable<sys_menu>().InSingleAsync("987654")),UpdateTime=DateTime.Now};
 bRoot.Id=await db.Insertable(bRoot).ExecuteReturnIdentityAsync();
 foreach(var id in new[]{"owner","legacy","ordinary"})await db.Insertable(new SysUserInfo{UserId=id,UserName=id,Password="original-password",NickName="旧姓名",Roles="R_ADMIN",PermissionKeys="legacy.direct",Enabled=true,CreateTime=DateTime.Now}).ExecuteCommandAsync();
 await db.Insertable(new SysPlatformAdministratorEntity{UserId="owner"}).ExecuteCommandAsync();
 foreach(var id in new[]{"owner","legacy","ordinary"})await db.Insertable(new SysPortalSessionEntity{SessionId=id,UserId=id,ExpiresAtUtc=DateTime.UtcNow.AddHours(1)}).ExecuteCommandAsync();
 ClaimsPrincipal Principal(string id,string? app=null)=>new(new ClaimsIdentity(new[]{new Claim("Id",id),new Claim("SessionId",id)}.Concat(app==null?[]:new[]{new Claim("AppCode",app)}),"test"));
 var principal=Principal("owner");var service=new SystemApplicationService(scope,new ConstantOptions<JWTTokenOptions>(new()));
 await service.SaveGrantAsync(principal,new(){UserId="legacy",AppCode="A",Enabled=true,UseLegacyPermissions=true,Permissions=["custom.unknown"],McpScopes=["old.mcp"],AllResources=true});
 await service.SaveGrantAsync(principal,new(){UserId="legacy",AppCode="B",Enabled=true,Permissions=["B-only"],LineCodes=["B-line"]});
 var before=JsonSerializer.Serialize(await db.Queryable<SysUserApplicationEntity>().Where(x=>x.UserId=="legacy").OrderBy(x=>x.Id).ToListAsync());
 var legacyUser=JsonSerializer.Serialize(await db.Queryable<SysUserInfo>().InSingleAsync("legacy"));
 db.DbMaintenance.DropTable("SysApplicationGrantTemplate");
 db.DbMaintenance.DropTable("SysRoleApplication");
 db.DbMaintenance.DropTable("SysUserRoleApplicationCutover");
 await Init();await Init();
 Check(before==JsonSerializer.Serialize(await db.Queryable<SysUserApplicationEntity>().Where(x=>x.UserId=="legacy").OrderBy(x=>x.Id).ToListAsync()),"existing A/B grants and timestamps unchanged across upgrade and repeat initialization");
 Check(legacyUser==JsonSerializer.Serialize(await db.Queryable<SysUserInfo>().InSingleAsync("legacy")),"legacy account password roles and direct permissions preserved");
 Check(!await db.Queryable<SysPlatformAdministratorEntity>().AnyAsync(x=>x.UserId=="legacy"),"legacy admin role not silently promoted on upgrade");
 var menu=await db.Queryable<sys_menu>().FirstAsync(x=>x.MenuName=="ApplicationAdministration");Check(menu.ParentId=="987654"&&menu.Path=="/system-applications","menu merged while old URL retained");
 var access=await service.GetAccessAsync(Principal("legacy","A"),true);Check(access.HasPermission("*")&&access.HasPermission("custom.unknown"),"old role inheritance still effective");
 var sources=JsonSerializer.SerializeToElement(await service.GetGrantSourcesAsync(principal,"legacy"));Check(sources.GetProperty("LegacyRoles").GetArrayLength()>0,"permission sources explain inherited roles");
 var editor=new UserInfoService(scope);var account=await editor.GetUserPermissionAsync("legacy");
 await service.SaveAccountAsync(principal,new(){Account=new(){userId="legacy",userName="legacy",nickName="新姓名",roles=account!.roles,enabled=true},Create=false,Grants=[]});
 Check(before==JsonSerializer.Serialize(await db.Queryable<SysUserApplicationEntity>().Where(x=>x.UserId=="legacy").OrderBy(x=>x.Id).ToListAsync()),"editing account only does not rewrite grants");
 Check((await db.Queryable<SysUserInfo>().InSingleAsync("legacy")).Password=="original-password","blank password preserves old password");
 var badName="rollback-user";
 try{await service.SaveAccountAsync(principal,new(){Create=true,Account=new(){userName=badName,password="test",roles=["R_USER"]},Grants=[new(){AppCode="B",UseLegacyPermissions=true}]});throw new Exception("expected failure");}catch(ArgumentException){}
 Check(!await db.Queryable<SysUserInfo>().AnyAsync(x=>x.UserName==badName),"invalid grant rolls account creation back");
 var newId=await service.SaveAccountAsync(principal,new(){Create=true,Account=new(){userName="new-user",password="test",roles=["R_USER"]},Grants=[new(){AppCode="A",Enabled=true,Permissions=["User"]}]});
 Check(await db.Queryable<SysUserApplicationEntity>().AnyAsync(x=>x.UserId==newId&&x.AppCode=="A"&&x.Enabled),"new account and app admission saved together");
 var bBefore=JsonSerializer.Serialize(await db.Queryable<SysUserApplicationEntity>().FirstAsync(x=>x.UserId=="legacy"&&x.AppCode=="B"));
 await service.SaveAccountAsync(principal,new(){Account=new(){userId="legacy",userName="legacy",roles=account.roles,enabled=true},Grants=[new(){AppCode="A",Enabled=true,UseLegacyPermissions=true,Permissions=["changed"]}]});
 Check(bBefore==JsonSerializer.Serialize(await db.Queryable<SysUserApplicationEntity>().FirstAsync(x=>x.UserId=="legacy"&&x.AppCode=="B")),"editing A leaves B grant unchanged");
 var template=await service.SaveTemplateAsync(principal,new(){Name="生产员工",Grant=new(){AppCode="A",Enabled=true,Permissions=["User"],LineCodes=["line"]}});
 Check((await service.GetTemplatesAsync(principal)).Any(x=>x.Id==template.Id),"template persisted and reloadable");
 var grantBefore=JsonSerializer.Serialize(await db.Queryable<SysUserApplicationEntity>().OrderBy(x=>x.Id).ToListAsync());template.Name="生产员工新版";template=await service.SaveTemplateAsync(principal,template);
 Check(grantBefore==JsonSerializer.Serialize(await db.Queryable<SysUserApplicationEntity>().OrderBy(x=>x.Id).ToListAsync()),"template edits never rewrite account grants");
 try{await service.SaveTemplateAsync(principal,new(){Id=template.Id,Version=0,Name="stale",Grant=template.Grant});throw new Exception("stale accepted");}catch(InvalidOperationException){Check(true,"stale template save rejected");}
 try{await service.SaveAccountAsync(Principal("ordinary"),new(){Create=true,Account=new(){userName="forbidden",password="test"}});throw new Exception("ordinary privilege");}catch(UnauthorizedAccessException){Check(true,"legacy admin role alone cannot use platform administration");}
 Check((await editor.GetUserPageAsync(new(){current=1,size=30})).records.Single(x=>x.userId==newId).applications.Any(x=>x.appCode=="A"&&x.enabled),"user list shows admission status");
 var roleTemplate = await service.SaveTemplateAsync(principal, new()
 {
     Name = "Shared role", Grant = new() { AppCode = "AB", Permissions = ["User"], McpScopes = ["project.read"] }
 });
 await service.SaveRoleApplicationsAsync(principal, "R_USER",
     [new() { AppCode = "A" }, new() { AppCode = "B", TemplateId = roleTemplate.Id }]);
 var roleUser = await service.SaveAccountAsync(principal, new()
 {
     Create = true, Account = new() { userName = "role-user", password = "test", roles = ["R_USER"], enabled = true }
 });
 await db.Insertable(new SysPortalSessionEntity { SessionId = roleUser, UserId = roleUser, ExpiresAtUtc = DateTime.UtcNow.AddHours(1) }).ExecuteCommandAsync();
 Check((await service.GetApplicationsAsync(Principal(roleUser))).Select(x => x.AppCode).SequenceEqual(["B"]),
     "new user enters B through role without account grant");
 var roleAccess = await service.GetChannelAccessAsync(roleUser, "B");
 Check(roleAccess.HasPermission("User") && roleAccess.McpScopes.Contains("project.read"),
     "background and MCP context inherit role template");
 var webAccess = await service.GetAccessAsync(Principal(roleUser, "B"), true);
 Check(webAccess.HasPermission("User"), "application token context inherits role template");
 try { await service.GetChannelAccessAsync(roleUser, "A"); throw new Exception("role leaked into A"); }
 catch (UnauthorizedAccessException) { Check(true, "B-only role has no A admission"); }
 roleTemplate.Name = "Published role";
 try { await service.SaveTemplateAsync(principal, roleTemplate); throw new Exception("template published without confirmation"); }
 catch (ArgumentException) { Check(true, "referenced template requires publication confirmation"); }
 roleTemplate.ConfirmPublish = true;
 roleTemplate = await service.SaveTemplateAsync(principal, roleTemplate);
 await service.SaveRoleApplicationsAsync(principal, "R_USER",
     [new() { AppCode = "A", TemplateId = roleTemplate.Id }, new() { AppCode = "B", TemplateId = roleTemplate.Id }]);
 var migration = JsonSerializer.SerializeToElement(await service.GetRoleMigrationAsync(principal, "R_USER", "A"));
 Check(!migration.EnumerateArray().Single(x => x.GetProperty("UserId").GetString() == newId).GetProperty("CanSwitch").GetBoolean(),
     "migration preview flags added MCP scope");
 await service.SaveGrantAsync(principal, new() { UserId = newId, AppCode = "A", Permissions = ["User"], McpScopes = ["project.read"] });
 Check(await service.MigrateRoleApplicationsAsync(principal, "R_USER", new() { AppCode = "A", UserIds = [newId] }) == 1,
     "equivalent account switches to role authorization");
 await service.SaveRoleApplicationsAsync(principal, "R_USER",
     [new() { AppCode = "A" }, new() { AppCode = "B", TemplateId = roleTemplate.Id }]);
 try { await service.GetChannelAccessAsync(newId, "A"); throw new Exception("old grant revived"); }
 catch (UnauthorizedAccessException) { Check(true, "revoking role access does not revive historical grant"); }
 Check(await db.Queryable<SysUserApplicationEntity>().AnyAsync(x => x.UserId == newId && x.AppCode == "A" && x.Enabled),
     "historical record remains stored after cutover");
 var mapper=new AutoMapper.MapperConfiguration(config=>config.AddProfile<上传MES.Config.AutoMapperConfigs>()).CreateMapper();
 var menus=new MenuService(scope,mapper);var instances=new SystemApplicationMenuService(scope,mapper);
 var controller=new calmadmin.Controllers.SystemApplicationsController(service){ControllerContext=new Microsoft.AspNetCore.Mvc.ControllerContext{HttpContext=new DefaultHttpContext{User=principal}}};
 var bAdministration=await db.Queryable<SysApplicationMenuEntryEntity>().FirstAsync(x=>x.AppCode=="B"&&x.PermissionKey=="ApplicationAdministration");
 var oldBDefinition=SystemApplicationMenuService.Read(bAdministration);
 Check(bAdministration.ParentId==bRoot.Id&&oldBDefinition.Path=="/system-applications","B menu migration keeps its old absolute URL");
 await controller.AdministrationSaveMenu("B",new(){Id=bAdministration.Id,ParentId=bRoot.Id,Name=oldBDefinition.MenuName,Path=oldBDefinition.Path,Label=oldBDefinition.MetaTitle,Component=oldBDefinition.Component,IsEnable=oldBDefinition.Status==true},false,instances,menus);
 Check(SystemApplicationMenuService.Read(await db.Queryable<SysApplicationMenuEntryEntity>().InSingleAsync(bAdministration.Id)).Path=="/system-applications","migrated B administration menu remains editable without changing URL");
 var sourceMenuCount=await db.Queryable<sys_menu>().CountAsync();
 await controller.AdministrationSaveMenu("B",new(){Name="IsolatedBMenu",Path="/isolated-b-menu",Label="B独立目录",Component="/index/index",ParentId=0},true,instances,menus);
 var bMenu=await db.Queryable<SysApplicationMenuEntryEntity>().FirstAsync(x=>x.AppCode=="B"&&x.DefinitionJson.Contains("IsolatedBMenu"));
 Check(bMenu!=null&&await db.Queryable<sys_menu>().CountAsync()==sourceMenuCount,"cross-app B menu creation does not alter A menu table");
 Check(await controller.AdministrationMenus("A",instances,scope,mapper) is Microsoft.AspNetCore.Mvc.JsonResult && await controller.AdministrationMenus("B",instances,scope,mapper) is Microsoft.AspNetCore.Mvc.JsonResult,"platform admin can load A and B management trees");
 await controller.AdministrationDeleteMenu("B",bMenu!.Id.ToString(),instances,menus);
 Check(!await db.Queryable<SysApplicationMenuEntryEntity>().AnyAsync(x=>x.Id==bMenu.Id),"B menu removal uses B instance ID");
 controller.ControllerContext.HttpContext.User=Principal("ordinary");
 try{await controller.AdministrationMenus("B",instances,scope,mapper);throw new Exception("cross-app access allowed");}catch(UnauthorizedAccessException){Check(true,"cross-app menu management rejects non-platform administrator");}
 await ScopedProcessChecks.RunAsync(scope, service, principal);
 Console.WriteLine("ALL UNIFIED ADMINISTRATION CHECKS PASSED");
}finally{SqlConnection.ClearAllPools();await new SqlCommand($"ALTER DATABASE [{name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{name}]",master).ExecuteNonQueryAsync();}
static void Check(bool ok,string message){if(!ok)throw new Exception(message);Console.WriteLine("PASS "+message);}
sealed class ConstantOptions<T>(T value):IOptionsMonitor<T>{public T CurrentValue=>value;public T Get(string? name)=>value;public IDisposable? OnChange(Action<T,string?> listener)=>null;}
