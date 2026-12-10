using Kun.Errors;
using Kun.Identity.Abstractions;
using Kun.Testing.Containers;

namespace Kun.Identity.Server.Tests;

public sealed class SystemSettingsTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task 系统设置持久化_乐观并发校验_以及登录与密码策略运行期生效()
    {
        await using var host = await AccountsHost.Start(postgres);
        var settings = host.Service.SystemSettings;

        var initial = await settings.ViewAsync(Ct);
        Assert.Equal(0, initial.Revision);
        Assert.Equal("dayGridMonth", initial.Schedule.DefaultView);
        Assert.False(initial.Log.AutoCleanEnabled);
        Assert.Equal("concurrent", initial.LoginPolicy.SingleLoginMode);

        // 1. 写入更新后的基础参数、日程设置、日志设置、登录策略与密码策略（要求至少 10 位且含大写与特殊字符）
        var input = new SystemSettingsInput(
            Revision: 0,
            Basic: new SystemBasicParams(
                SystemName: "企业协同测试平台",
                SystemVersion: "v1.0.0",
                Copyright: "© 2026 测试企业",
                CompanyAddress: "苏州市工业园区",
                SystemDescription: "平台基础参数测试",
                StandingSwitch: true,
                OrgLevel: 6,
                PositionLevel: 5,
                DefaultPositionName: "工程师"),
            Schedule: new SystemScheduleSettings(
                DefaultView: "timeGridWeek",
                ShowLunarCalendar: false,
                FirstDay: 0,
                DefaultDurationMinutes: 90),
            Log: new SystemLogSettings(
                RecordOperateLog: true,
                RecordErrorLog: true,
                AutoCleanEnabled: true,
                CleanPeriodDays: 15),
            LoginPolicy: new SystemLoginPolicy(
                SingleLoginMode: "single",
                MaxConcurrentSessions: 3,
                SessionTimeoutMinutes: 120,
                MaxFailedAttempts: 3,
                LockoutMode: "lock",
                LockoutMinutes: 10,
                EnableCaptcha: false,
                CaptchaTrigger: "after_failures",
                CaptchaLength: 4,
                LastLoginPromptEnabled: true,
                IpWhitelistEnabled: true,
                IpWhitelist: ["10.20.0.0/16", "192.168.5.8"]),
            PasswordPolicy: new SystemPasswordPolicy(
                PeriodicUpdateEnabled: true,
                UpdateCycleDays: 90,
                RemindAdvanceDays: 7,
                StrengthLimitEnabled: true,
                MinLengthEnabled: true,
                MinLength: 10,
                RequireDigit: true,
                RequireLowercase: true,
                RequireUppercase: true,
                RequireSymbol: true,
                DisallowOldPasswords: true,
                OldPasswordCount: 3,
                ForceChangeInitialPassword: false,
                NewUserDefaultPassword: "Jx@2026Safe!"));

        await settings.EditAsync(input, Ct);

        var saved = await settings.ViewAsync(Ct);
        Assert.Equal(1, saved.Revision);
        Assert.Equal("企业协同测试平台", saved.Basic.SystemName);
        Assert.Equal(6, saved.Basic.OrgLevel);
        Assert.Equal("timeGridWeek", saved.Schedule.DefaultView);
        Assert.Equal(15, saved.Log.CleanPeriodDays);
        Assert.Equal(["10.20.0.0/16", "192.168.5.8"], saved.LoginPolicy.IpWhitelist);

        // 2. 旧修订号并发写入应返回 409 CONFLICT (#/revision)
        var conflict = await Assert.ThrowsAsync<ErrorException>(() => settings.EditAsync(input, Ct));
        Assert.Equal(PlatformErrors.Conflict, conflict.Error.Code);
        Assert.Equal("#/revision", conflict.Error.Pointer);

        // 3. 密码策略运行期生效：缺少大写字母或长度不足 10 位的新账号密码被拦截
        var weakError = await Assert.ThrowsAsync<ErrorException>(async () =>
        {
            using var weakProof = AccountSupport.Proof("lowercase123!");
            await host.Service.Accounts.CreatePersonAsync(new CreatePerson(
                "弱密码用户",
                [new IdentifierInput(IdentifierKind.Username, "weakuser", true)])
            {
                InitialPassword = weakProof,
                PlatformAccess = true
            }, Ct);
        });
        Assert.Equal(IdentityErrors.PasswordPolicyViolation, weakError.Error.Code);

        using var strongInit = AccountSupport.Proof("Strong@2026!");
        var person = await host.Service.Accounts.CreatePersonAsync(new CreatePerson(
            "合规管理员",
            [new IdentifierInput(IdentifierKind.Username, "policyadmin", true)])
        {
            InitialPassword = strongInit,
            RequirePasswordChange = false,
            PlatformAccess = true
        }, Ct);

        // 4. 登录策略 IP 白名单运行期生效：非白名单外网 IP 被拒，白名单网段内 IP 放行
        var denied = await host.Service.SignIn.SignInAsync(
            AccountSupport.Input("policyadmin", "Strong@2026!"),
            new LoginContext(RemoteAddress: "203.0.113.9"),
            Ct);
        Assert.Equal(SignInStatus.Failed, denied.Status);
        Assert.Equal(PlatformErrors.AuthzDenied, denied.Error?.Code);

        var allowed = await host.Service.SignIn.SignInAsync(
            AccountSupport.Input("policyadmin", "Strong@2026!"),
            new LoginContext(RemoteAddress: "10.20.3.15"),
            Ct);
        Assert.Equal(SignInStatus.Authenticated, allowed.Status);

        // 5. 单一登录模式运行期生效：同端再次登录自动踢掉前一个会话
        var second = await host.Service.SignIn.SignInAsync(
            AccountSupport.Input("policyadmin", "Strong@2026!"),
            new LoginContext(RemoteAddress: "192.168.5.8"),
            Ct);
        Assert.Equal(SignInStatus.Authenticated, second.Status);
        var activeSessions = await host.Service.ListSessionsAsync(person.Id, Ct);
        Assert.Single(activeSessions);
        Assert.Equal(second.Session!.SessionId, activeSessions[0].Id);
    }
}
