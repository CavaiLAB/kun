namespace Kun.Identity.Server.Tests;

public sealed class NativeApplicationTests
{
    [Fact]
    public void 注册应用时保留已有按钮授权标识()
    {
        var catalog = NativeApplications.All;
        Assert.Contains(catalog, a => a.Code == "intelligence_center" && !a.Enabled && a.Menus.Length == 5);
        Assert.Contains(catalog, a => a.Code == "compute_inference" && !a.Enabled && a.Menus.Length == 6);
        Assert.Contains(catalog, a => a.Code == "ai_gateway" && !a.Enabled && a.Menus.Length == 7);
        var migrated = catalog.Where(a => a.Code is "intelligence_center" or "compute_inference" or "ai_gateway" or "ota_market")
            .SelectMany(a => a.Menus).ToArray();
        Assert.Equal(25, migrated.Select(m => m.Id).Distinct().Count());
        Assert.Equal(25, migrated.Select(m => m.Code).Distinct().Count());
        Assert.Equal(39, migrated.SelectMany(m => m.Buttons).Select(b => b.Code).Distinct().Count());
        Assert.Contains(catalog, a => a.Code == "ota_market" && !a.Enabled && a.Menus.Length == 7);
        Assert.Contains(catalog, a => a.Code == "k3s_observability" && !a.Enabled && a.Menus.Length == 6);
        var doc = new OrgRbacDocument();
        OrgConsoleService.EnsureNativeMenus(doc);
        var buttons = doc.Menus.SelectMany(menu => menu.Buttons).Select(b => b.Id).ToArray();
        Assert.NotEmpty(buttons);
        OrgConsoleService.EnsureNativeMenus(doc);
        Assert.Equal(buttons, doc.Menus.SelectMany(menu => menu.Buttons).Select(b => b.Id).ToArray());
        Assert.Equal(catalog.Sum(a => a.Menus.Length), doc.Menus.Count);
    }

    [Fact]
    public void 旧版主系统内嵌智能中心与模型菜单平滑裁剪并迁移至独立应用()
    {
        var legacyBtnId = Guid.CreateVersion7();
        var roleId = Guid.CreateVersion7();
        var doc = new OrgRbacDocument
        {
            Menus =
            [
                new("home", "dir-workbench", "system", "mainSystem", "平台管理后台", "Web", "概览", "home", "House", "#1664FF", 2,
                    "admin/?section=home", "pages/home", "_self", null, 1, true, false, true, "", [], [], [], []),
                new("dir-intelligence", null, "system", "mainSystem", "平台管理后台", "Web", "智能中心", "intelligence", "Bot", "#1664FF", 1,
                    "", "", "_self", null, 10, true, false, true, "", [], [], [], []),
                new("agent-services", "dir-intelligence", "system", "mainSystem", "平台管理后台", "Web", "智能服务", "agent-services", "Bot", "#1664FF", 2,
                    "admin/?section=agent-services", "pages/agent-services", "_self", null, 1, true, false, true, "", [], [], [], []),
                new("models", "dir-intelligence", "system", "mainSystem", "平台管理后台", "Web", "模型服务", "models", "Boxes", "#1664FF", 2,
                    "admin/?section=models", "pages/models", "_self", null, 2, true, false, true, "",
                    [new(legacyBtnId, "配置模型", "btn_edit", 1, true, true, "")], [], [], []),
                new("mcp-services", "dir-intelligence", "system", "mainSystem", "平台管理后台", "Web", "MCP 服务", "mcp-services", "Plug", "#1664FF", 2,
                    "admin/?section=mcp-services", "pages/mcp-services", "_self", null, 3, true, false, true, "", [], [], [], []),
                new("plugins", "dir-intelligence", "system", "mainSystem", "平台管理后台", "Web", "插件市场", "plugins", "Puzzle", "#1664FF", 2,
                    "admin/?section=plugins", "pages/plugins", "_self", null, 4, true, false, true, "", [], [], [], [])
            ],
            Roles =
            [
                new(roleId, "role.custom_ops", "自定义角色", "user", false, "self", ["home", "models", "mcp-services"], ["btn_edit"], [])
            ],
            Grants =
            {
                ["role:" + roleId.ToString("D")] = new(["home", "models", "mcp-services"], [legacyBtnId.ToString("D")], [], [], [], [], ["mainSystem"])
            }
        };

        OrgConsoleService.PruneLegacyMainSystemIntelligenceMenus(doc);
        OrgConsoleService.EnsureNativeMenus(doc);

        Assert.DoesNotContain(doc.Menus, m => m.AppCode == "mainSystem" && m.Id is "dir-intelligence" or "agent-services" or "models" or "mcp-services" or "plugins");
        Assert.Contains(doc.Menus, m => m.AppCode == "ai_gateway" && m.Id == "models" && m.Code == "inference.models");
        Assert.Contains(doc.Menus, m => m.AppCode == "intelligence_center" && m.Id == "agent-services" && m.Code == "intel.agents");
        Assert.Contains(doc.Menus, m => m.AppCode == "intelligence_center" && m.Id == "plugins" && m.Code == "intel.plugins");
        Assert.Equal(["home"], doc.Roles[0].MenuIds);
        Assert.Equal(["home"], doc.Grants["role:" + roleId.ToString("D")].MenuIds);
        Assert.Empty(doc.Grants["role:" + roleId.ToString("D")].ButtonIds);
    }

    [Fact]
    public void 跨应用拆分保留旧按钮标识和授权引用且不自动开通()
    {
        var doc = new OrgRbacDocument();
        OrgConsoleService.EnsureNativeMenus(doc);
        var moved = doc.Menus.Where(m => m.AppCode == "ai_gateway").ToArray();
        var ids = moved.SelectMany(m => m.Buttons).Select(b => b.Id.ToString("D")).ToArray();
        foreach (var m in moved)
            doc.Menus[doc.Menus.IndexOf(m)] = m with { AppCode = m.Code.StartsWith("intel.", StringComparison.Ordinal) ? "intelligence_center" : "compute_inference" };
        doc.Grants["role:test"] = new([.. moved.Select(m => m.Id)], ids, [], [], [], [], ["compute_inference"]);
        OrgConsoleService.EnsureNativeMenus(doc);
        OrgConsoleService.EnsureNativeMenus(doc);
        var current = doc.Menus.Where(m => m.AppCode == "ai_gateway").ToArray();
        Assert.Equal(moved.Length, current.Length);
        Assert.Equal(ids, current.SelectMany(m => m.Buttons).Select(b => b.Id.ToString("D")));
        Assert.Equal(ids, doc.Grants["role:test"].ButtonIds);
        Assert.DoesNotContain("ai_gateway", doc.Grants["role:test"].AppCodes ?? []);
    }

    [Fact]
    public void 拒绝重复的路由与权限以及不存在的入口()
    {
        var app = NativeApplications.All[0];
        var menu = app.Menus.First(m => m.Buttons.Length > 0);
        Assert.Throws<InvalidDataException>(() => NativeApplications.Validate([app, app with { Code = "other" }]));
        Assert.Throws<InvalidDataException>(() => NativeApplications.Validate([app with { EntryRoute = "missing" }]));
        Assert.Throws<InvalidDataException>(() => NativeApplications.Validate([app with
        {
            EntryRoute = menu.Id,
            Menus = [menu with { Buttons = [menu.Buttons[0], menu.Buttons[0]] }]
        }]));
    }
}
