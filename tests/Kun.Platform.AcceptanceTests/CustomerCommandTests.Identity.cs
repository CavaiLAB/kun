using System.Net;
using System.Net.Http.Json;
using Kun.Core.MultiTenancy;
using Kun.Errors;
using Kun.Identity.Abstractions;
using Kun.Runtime;
using Kun.Tenancy;
using Kun.Testing.Containers;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;

namespace Kun.Platform.AcceptanceTests;

// 内置账号模型挂进真实的 CRM 参考宿主：租户目录、配额与开通编排都是宿主里真实的 Tenancy，
// 用来验收需要「身份 × 租户」两边都是真的才能证明的几条（R81 / R95 / R97 与开通编排第 5 步）。
public sealed partial class IdentityAuthzTests(PostgresFixture postgres) : CrmHostFixture(postgres), IClassFixture<PostgresFixture>
{
    [Fact]
    public async Task 租户管理员经统一登录流水线登录_令牌只带本租户_只看到本租户数据_以A的令牌请求B的记录id是404()
    {
        await using var host = await Start(identity: true);
        Guid[] customersA = [Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7()], customersB = [Guid.CreateVersion7(), Guid.CreateVersion7()];
        foreach (var (tenant, ids) in new[] { (A, customersA), (B, customersB) })
            foreach (var id in ids)
                await Admin($"INSERT INTO plugin_qian_sample_crm.customers (id, tenant_id, name, created_at, is_deleted) VALUES ('{id}', '{tenant}', 'customer-{id:N}', now(), false);");
        var (personA, phoneA) = await NewPerson(host, "管理员甲"); var memberA = await Join(host, A, personA.Id, "管理员甲", administrator: true);
        var (personB, phoneB) = await NewPerson(host, "管理员乙"); var memberB = await Join(host, B, personB.Id, "管理员乙", administrator: true);

        var tokensA = await UserTokens(host, phoneA);
        var accessA = new JsonWebToken(tokensA.AccessToken);
        Assert.Equal((A, memberA.Id.ToString("D"), personA.Id.ToString("D"), "user"),
            (accessA.GetClaim("tenant_id").Value, accessA.GetClaim("membership_id").Value, accessA.Subject, accessA.GetClaim("principal_kind").Value));
        Assert.DoesNotContain(accessA.Claims, claim => claim.Type is "permissions" or "permission" or "roles" or "role");
        // 只看到本租户数据。
        using (var list = await AsUser(host, tokensA.AccessToken, "/_test/user-customers"))
        {
            Assert.Equal(HttpStatusCode.OK, list.StatusCode);
            var page = (await list.Content.ReadFromJsonAsync<CustomerPage>(Ct))!;
            Assert.Equal(customersA.Order(), page.Items.Select(item => item.Id).Order());
            Assert.All(page.Items, item => Assert.Equal(A, item.TenantId));
        }
        // 请求里写 B 也不起作用：租户只取自已验证的令牌。
        using (var spoofed = await AsUser(host, tokensA.AccessToken, $"/_test/user-customers?tenant_id={B}"))
            Assert.Equal(customersA.Order(), (await spoofed.Content.ReadFromJsonAsync<CustomerPage>(Ct))!.Items.Select(item => item.Id).Order());
        // 以 A 的令牌直接请求 B 的记录 id：404（不是 403，不泄露记录是否存在）；自己的记录正常。
        foreach (var id in customersB)
            using (var cross = await AsUser(host, tokensA.AccessToken, "/_test/user-customers/" + id))
                Assert.Equal(HttpStatusCode.NotFound, cross.StatusCode);
        using (var own = await AsUser(host, tokensA.AccessToken, "/_test/user-customers/" + customersA[0]))
            Assert.Equal(customersA[0], (await own.Content.ReadFromJsonAsync<CustomerItem>(Ct))!.Id);

        // 乙方管理员对称。
        var tokensB = await UserTokens(host, phoneB);
        Assert.Equal((B, memberB.Id.ToString("D")), (new JsonWebToken(tokensB.AccessToken).GetClaim("tenant_id").Value, new JsonWebToken(tokensB.AccessToken).GetClaim("membership_id").Value));
        using (var list = await AsUser(host, tokensB.AccessToken, "/_test/user-customers"))
            Assert.Equal(customersB.Order(), (await list.Content.ReadFromJsonAsync<CustomerPage>(Ct))!.Items.Select(item => item.Id).Order());
        foreach (var id in customersA)
            using (var cross = await AsUser(host, tokensB.AccessToken, "/_test/user-customers/" + id))
                Assert.Equal(HttpStatusCode.NotFound, cross.StatusCode);

        // 篡改令牌里的租户（保留签名）、没有令牌：一律 401。
        using (var forged = await AsUser(host, WithForgedTenant(tokensA.AccessToken, B), "/_test/user-customers/" + customersB[0]))
            Assert.Equal(HttpStatusCode.Unauthorized, forged.StatusCode);
        using (var anonymous = await AsUser(host, null, "/_test/user-customers"))
            Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
    }

    [Fact]
    public async Task 用户配额为5时第6个成员创建被真实配额端口拒绝_租户管理员计入_平台超管不计入_并发创建不越过上限()
    {
        await using var host = await Start(identity: true);
        await Admin($"UPDATE plugin_qian_tenancy.tenants SET quotas = '{{\"users\":5}}' WHERE id = '{A}'::uuid;");
        var tenant = host.App.Services.GetRequiredService<ITenantContext>();
        var counter = host.Identity.Loader!.GetContext("identity", ScopeKey.Global).Inject<ITenantUserCounter>(TenantSettings.UserCounterKey);
        async Task<int> Users() { using var scope = tenant.BeginScope(Guid.ParseExact(A, "D")); return await counter.CountUsersAsync(Ct); }
        async Task<string?> TryJoin(Person person)
        {
            try { await Join(host, A, person.Id, "成员"); return null; }
            catch (ErrorException failure) { Assert.Equal("5", failure.Error.Args["limit"]); return failure.Error.Code.Code; }
        }

        // 租户管理员计入：1 位管理员 + 3 位成员 = 4。
        await Join(host, A, (await NewPerson(host, "管理员")).Person.Id, "管理员", administrator: true);
        for (var index = 0; index < 3; index++) await Join(host, A, (await NewPerson(host, $"成员{index}")).Person.Id, $"成员{index}");
        Assert.Equal(4, await Users());
        // 4/5 时 6 个并发创建恰好 1 个成功，其余被拒绝：计数与写入在同一把锁里，不会越过上限。
        var candidates = new List<Person>();
        for (var index = 0; index < 6; index++) candidates.Add((await NewPerson(host, $"候选{index}")).Person);
        var results = await Task.WhenAll(candidates.Select(TryJoin));
        Assert.Equal(1, results.Count(code => code is null));
        Assert.Equal(5, results.Count(code => code == "CARDINALITY_USER_LIMIT"));
        Assert.Equal(5, await Users());
        // 第 6 个：真实配额端口给出结构化的 422 CARDINALITY_USER_LIMIT。
        var sixth = (await NewPerson(host, "第六个")).Person;
        var rejected = await Assert.ThrowsAsync<ErrorException>(() => Join(host, A, sixth.Id, "第六个"));
        Assert.Equal(("CARDINALITY_USER_LIMIT", 422, "5"), (rejected.Error.Code.Code, rejected.Error.Code.Status, rejected.Error.Args["limit"]));
        // 平台超管不计入：满额时仍可加入，计数不变。
        var superadmin = (await NewPerson(host, "平台超管", platform: true)).Person;
        await Join(host, A, superadmin.Id, "平台超管");
        Assert.Equal(5, await Users());
        // 其他租户不受影响（B 没有设置上限）。
        await Join(host, B, sixth.Id, "第六个");
    }
}
