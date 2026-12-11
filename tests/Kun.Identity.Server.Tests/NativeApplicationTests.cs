namespace Kun.Identity.Server.Tests;

public sealed class NativeApplicationTests
{
    [Fact]
    public void 注册应用时保留已有按钮授权标识()
    {
        var catalog = NativeApplications.All;
        Assert.Contains(catalog, a => a.Code == "ota_market" && !a.Enabled && a.Menus.Length == 7);
        Assert.Contains(catalog, a => a.Code == "k3s_observability" && a.Enabled);
        var doc = new OrgRbacDocument();
        OrgConsoleService.EnsureNativeMenus(doc);
        var buttons = doc.Menus.SelectMany(menu => menu.Buttons).Select(b => b.Id).ToArray();
        Assert.NotEmpty(buttons);
        OrgConsoleService.EnsureNativeMenus(doc);
        Assert.Equal(buttons, doc.Menus.SelectMany(menu => menu.Buttons).Select(b => b.Id).ToArray());
        Assert.Equal(catalog.Sum(a => a.Menus.Length), doc.Menus.Count);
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
