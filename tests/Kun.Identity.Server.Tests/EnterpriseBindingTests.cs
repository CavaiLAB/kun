using Kun.Errors;
using Kun.Identity.Abstractions;
using Kun.Tenancy;
using Kun.Testing.Containers;
using Npgsql;
using static Kun.Identity.Server.Tests.AccountSupport;

namespace Kun.Identity.Server.Tests;

public sealed class EnterpriseBindingTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task 空库各提交点断电后双副本续做_不可变目录和成员_完成后不复活权限(int interruption)
    {
        await using var first = await AccountsHost.Start(postgres, singleEnterprise: true);
        first.Tenants.ProvisionSpaces = true;
        var (owner, _) = await CreatePerson(first, platform: true);
        await Assert.ThrowsAsync<OperationCanceledException>(() => first.Service.OrgConsole.BindEnterpriseAsync(owner.Id, Ct, step =>
        {
            if (step == interruption) throw new OperationCanceledException();
        }));
        Assert.Equal(interruption.ToString(System.Globalization.CultureInfo.InvariantCulture), await first.Text("SELECT step FROM plugin_kun_identity.enterprise_binding"));
        var expected = Guid.Parse(await first.Text("SELECT enterprise_id FROM plugin_kun_identity.enterprise_binding"));
        var member = Guid.Parse(await first.Text("SELECT membership_id FROM plugin_kun_identity.enterprise_binding"));
        await using var second = await AccountsHost.Start(postgres, primary: first, singleEnterprise: true);
        var results = await Task.WhenAll(first.Service.OrgConsole.BindEnterpriseAsync(owner.Id, Ct), second.Service.OrgConsole.BindEnterpriseAsync(null, Ct));
        Assert.All(results, id => Assert.Equal(expected, id));
        Assert.NotEqual(Guid.Empty, expected);
        Assert.Equal("1", await first.Text("SELECT count(*) FROM plugin_kun_identity.org_spaces WHERE directory_backed"));
        Assert.Equal("1", await first.Text("SELECT count(*) FROM plugin_kun_identity.org_rbac_config"));
        Assert.Equal("1", await first.Text("SELECT count(*) FROM plugin_kun_identity.memberships WHERE id = @m AND is_tenant_administrator", ("m", member)));
        Assert.Equal("2", await first.Text("SELECT count(*) FROM plugin_kun_identity.member_relations WHERE membership_id = @m AND is_primary", ("m", member)));
        await Assert.ThrowsAsync<PostgresException>(() => first.Text("UPDATE plugin_kun_identity.enterprise_binding SET enterprise_id = @t", ("t", Guid.NewGuid())));
        await Assert.ThrowsAsync<PostgresException>(() => first.Text("DELETE FROM plugin_kun_identity.enterprise_binding"));
        using (first.Tenant.BeginScope(expected))
            await first.Accounts.SetTenantAdministratorAsync(member, false, Ct);
        Assert.Equal(expected, await second.Service.OrgConsole.BindEnterpriseAsync(owner.Id, Ct));
        Assert.Equal("0", await first.Text("SELECT count(*) FROM plugin_kun_identity.memberships WHERE is_tenant_administrator"));
    }

    [Fact]
    public async Task 存量企业只认领真实目录_同一人原成员被复用_普通登录和邀请排除其他企业()
    {
        await using var host = await AccountsHost.Start(postgres, singleEnterprise: true);
        var (owner, phone) = await CreatePerson(host, platform: true);
        var org = host.Service.OrgConsole;
        await Assert.ThrowsAsync<ErrorException>(() => org.BindEnterpriseAsync(owner.Id, Ct)); // 目录不支持创建
        Assert.Equal("0", await host.Text("SELECT count(*) FROM plugin_kun_identity.org_spaces"));
        var existing = host.Tenants.Add("existing");
        var join = await Join(host, existing, owner.Id);
        Assert.Equal(existing.Id, await org.BindEnterpriseAsync(owner.Id, Ct));
        var other = host.Tenants.Add("other");
        await Join(host, other, owner.Id);
        var login = await host.SignIn.SignInAsync(Input(phone, Password), new LoginContext(), Ct);
        Assert.Equal(SignInStatus.Authenticated, login.Status);
        Assert.Equal(join.Id, login.Session!.MembershipId);
        Assert.Equal(existing.Id, login.Session.TenantId);
        var change = await host.SignIn.BeginSwitchAsync(login.Session, new LoginContext(), Ct);
        Assert.Contains(change.Choices, c => c.IsPlatform);
        Assert.DoesNotContain(change.Choices, c => c.TenantId == other.Id);
        var denied = await host.SignIn.SignInAsync(Input(phone, Password, tenant: other.Id), new LoginContext(), Ct);
        Assert.False(denied.Succeeded);
        await Assert.ThrowsAsync<ErrorException>(() => org.RequireSpaceAsync(other.Id, Ct));
        await Assert.ThrowsAsync<ErrorException>(() => org.CreateInvitationsAsync(other.Id, owner.Id.ToString("D"),
            new InvitationInput("link", null, Guid.NewGuid(), null, null, 1, null), Ct));
        await Assert.ThrowsAsync<ErrorException>(() => org.CreateSpaceAsync(new SpaceInput("third", "第三空间"), "operator", Ct));
        host.Tenants.Remove(existing.Id);
        Assert.False((await host.SignIn.SignInAsync(Input(phone, Password), new LoginContext(), Ct)).Succeeded);
    }

    [Fact]
    public async Task 运营入口单独核实平台资格_无企业成员或成员停用仍可显式进入_不能替普通成员提权()
    {
        await using var host = await AccountsHost.Start(postgres, singleEnterprise: true);
        var (owner, phone) = await CreatePerson(host, platform: true);
        var tenant = host.Tenants.Add("existing");
        var member = await Join(host, tenant, owner.Id);
        await host.Service.OrgConsole.BindEnterpriseAsync(owner.Id, Ct);
        using (host.Tenant.BeginScope(tenant.Id))
            await host.Accounts.SetMembershipStatusAsync(member.Id, AccountStatuses.Disabled, "ops", Ct);
        var net = new LoginContext();
        Assert.False((await host.SignIn.SignInAsync(Input(phone, Password), net, Ct)).Succeeded);
        var direct = await host.SignIn.SignInAsync(Input(phone, Password) with { PlatformLogin = true }, net, Ct);
        Assert.Equal(SignInStatus.Authenticated, direct.Status);
        Assert.Null(direct.Session!.TenantId);
        Assert.Null(direct.Session.MembershipId);
        Assert.False((await host.SignIn.SignInAsync(Input(phone, Password, tenant: tenant.Id) with { PlatformLogin = true }, net, Ct)).Succeeded);
        var (ordinary, user) = await CreatePerson(host);
        await Join(host, tenant, ordinary.Id, admin: true);
        Assert.False((await host.SignIn.SignInAsync(Input(user, Password) with { PlatformLogin = true }, net, Ct)).Succeeded);
        Assert.Equal(tenant.Id, (await host.SignIn.SignInAsync(Input(user, Password), net, Ct)).Session!.TenantId);
        var (operatorOnly, login) = await CreatePerson(host, platform: true, requireChange: true);
        var challenge = await host.SignIn.SignInAsync(Input(login, Password) with { PlatformLogin = true }, net, Ct);
        Assert.Equal(SignInStatus.PasswordChangeRequired, challenge.Status);
        using var proof = Proof("Replaced-Correct-Horse-17");
        var changed = await host.SignIn.ChangeInitialPasswordAsync(new InitialPasswordChange(challenge.Ticket!.Token, proof), net, Ct);
        Assert.Equal(SignInStatus.Authenticated, changed.Status);
        Assert.Equal(operatorOnly.Id, changed.Session!.PersonId);
        Assert.Null(changed.Session.TenantId);
        Assert.Null(changed.Session.MembershipId);
    }

    [Fact]
    public async Task 多企业存量库要求显式有效选择_重启不能改绑()
    {
        await using var host = await AccountsHost.Start(postgres, singleEnterprise: true);
        var (owner, _) = await CreatePerson(host, platform: true);
        var one = host.Tenants.Add("first");
        var two = host.Tenants.Add("second");
        await Assert.ThrowsAsync<ErrorException>(() => host.Service.OrgConsole.BindEnterpriseAsync(owner.Id, Ct));
        await using var selected = await AccountsHost.Start(postgres, primary: host, singleEnterprise: true, defaultEnterprise: two.Id);
        host.Tenants.SetStatus(two.Id, TenantStatus.Suspended);
        await Assert.ThrowsAsync<ErrorException>(() => selected.Service.OrgConsole.BindEnterpriseAsync(owner.Id, Ct));
        host.Tenants.SetStatus(two.Id, TenantStatus.Active);
        Assert.Equal(two.Id, await selected.Service.OrgConsole.BindEnterpriseAsync(owner.Id, Ct));
        await using var changed = await AccountsHost.Start(postgres, primary: host, singleEnterprise: true, defaultEnterprise: one.Id);
        await Assert.ThrowsAsync<ErrorException>(() => changed.Service.OrgConsole.BindEnterpriseAsync(owner.Id, Ct));
        Assert.Equal(two.Id, await host.Service.OrgConsole.BindEnterpriseAsync(owner.Id, Ct));
    }
}
