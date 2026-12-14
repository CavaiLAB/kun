using System.Net;
using Kun.Testing.Containers;
using Microsoft.Extensions.DependencyInjection;

namespace Kun.Identity.Server.Tests;

public sealed class SystemPermissionsTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static readonly string[] OtaRoleMenus = ["dsh-chat", "ota-overview", "ota-apps"];
    private static readonly string[] OtaRoleApps = ["dsh_client", "ota_market"];
    private static readonly string[] MutexAndCardinality = ["mutex", "cardinality"];
    private static readonly string[] PrerequisiteOnly = ["prerequisite"];
    private static readonly string[] DeptFullMenus = ["home", "users", "app-daily-report"];
    private static readonly string[] SubEscalatedMenus = ["home", "users", "roles", "app-daily-report"];
    private static readonly string[] DeptPrunedMenus = ["home", "app-daily-report"];
    private static readonly string[] YieldBoardMenus = ["app-yield-board"];
    private static readonly string[] DailyReportMenus = ["app-daily-report"];
    private static readonly string[] ComputeGrantMenus = ["inference.models", "inference.playground"];
    private static readonly string[] ComputeGrantButtons = ["model.test", "playground.chat"];

    [Fact]
    public async Task 组织岗位扩展_双向互斥与先决基数约束_用户组与批量导入导出完整闭环()
    {
        await using var host = await OrgConsoleTests.Start(postgres);
        var (tenant, _, admin) = await OrgConsoleTests.AdminAsync(host);
        var root = await OrgConsoleTests.RootAsync(admin, tenant);

        // 1. 新建子组织：编码留空自动生成，且自动创建默认岗位并设为初始责任岗位；空组织可级联删除默认岗位
        var tempDept = await OrgConsoleTests.RequestAsync(admin, HttpMethod.Post, $"api/integrations/org-console/{tenant}/orgs",
            new { parentId = root, orgType = "dept", name = "临时工艺组", description = "测试自动默认岗位" });
        Assert.Equal(HttpStatusCode.OK, tempDept.Status);
        var tempDeptId = tempDept.Body.GetProperty("id").GetGuid();
        Assert.StartsWith("zz.", tempDept.Body.GetProperty("code").GetString(), StringComparison.Ordinal);
        Assert.NotEqual(Guid.Empty, tempDept.Body.GetProperty("dutyPositionId").GetGuid());
        Assert.Equal(HttpStatusCode.NoContent, (await OrgConsoleTests.RequestAsync(admin, HttpMethod.Delete, $"api/integrations/org-console/{tenant}/orgs/{tempDeptId}")).Status);

        // 2. 7 类组织类型校验（agency -> office -> unit）
        Assert.True(OrgConsoleService.AllowsOrganizationType(null, "agency"));
        Assert.True(OrgConsoleService.AllowsOrganizationType("agency", "office"));
        Assert.True(OrgConsoleService.AllowsOrganizationType("office", "unit"));
        Assert.False(OrgConsoleService.AllowsOrganizationType("office", "company"));

        var dept = await OrgConsoleTests.RequestAsync(admin, HttpMethod.Post, $"api/integrations/org-console/{tenant}/orgs",
            new { parentId = root, orgType = "dept", name = "总装车间", code = "dept.assembly", sortOrder = 5, description = "核心总装产线" });
        Assert.Equal(HttpStatusCode.OK, dept.Status);
        var deptId = dept.Body.GetProperty("id").GetGuid();

        // 3. 岗位双向互斥同步、基数约束与先决约束校验
        var posA = await OrgConsoleTests.RequestAsync(admin, HttpMethod.Post, $"api/integrations/org-console/{tenant}/positions",
            new { organizationId = deptId, name = "出纳岗", isResponsible = false, isDefault = false });
        Assert.Equal(HttpStatusCode.OK, posA.Status);
        var posAId = posA.Body.GetProperty("id").GetGuid();

        var posB = await OrgConsoleTests.RequestAsync(admin, HttpMethod.Post, $"api/integrations/org-console/{tenant}/positions",
            new
            {
                organizationId = deptId,
                name = "稽核岗",
                isResponsible = false,
                isDefault = false,
                isCondition = true,
                constraintTypes = MutexAndCardinality,
                mutexPositionIds = new[] { posAId },
                maxHolders = 1,
                maxPermissions = 2
            });
        Assert.Equal(HttpStatusCode.OK, posB.Status);
        var posBId = posB.Body.GetProperty("id").GetGuid();

        // 验证 posA 已被自动双向写入互斥岗位 posBId，并支持将顶级岗位设为责任岗位
        var dirAfterPos = await OrgConsoleTests.RequestAsync(admin, HttpMethod.Get, $"api/integrations/org-console/{tenant}/directory");
        var posAView = dirAfterPos.Body.GetProperty("positions").EnumerateArray().Single(p => p.GetProperty("id").GetGuid() == posAId);
        Assert.True(posAView.GetProperty("isCondition").GetBoolean());
        Assert.Contains(posAView.GetProperty("mutexPositionIds").EnumerateArray(), x => x.GetGuid() == posBId);

        var dutyRes = await OrgConsoleTests.RequestAsync(admin, HttpMethod.Post, $"api/integrations/org-console/{tenant}/positions/{posBId}/duty");
        Assert.Equal(HttpStatusCode.OK, dutyRes.Status);

        // 先决岗位约束：必须先具备 posA 才能加入 posC，且已被引用的先决岗位 posA 禁止开启多级先决链
        var posC = await OrgConsoleTests.RequestAsync(admin, HttpMethod.Post, $"api/integrations/org-console/{tenant}/positions",
            new
            {
                organizationId = deptId,
                name = "高级出纳主管岗",
                isResponsible = false,
                isDefault = false,
                isCondition = true,
                constraintTypes = PrerequisiteOnly,
                prerequisitePositionIds = new[] { posAId }
            });
        Assert.Equal(HttpStatusCode.OK, posC.Status);
        var posCId = posC.Body.GetProperty("id").GetGuid();

        var chainAttempt = await OrgConsoleTests.RequestAsync(admin, HttpMethod.Put, $"api/integrations/org-console/{tenant}/positions/{posAId}",
            new
            {
                organizationId = deptId,
                name = "出纳岗",
                isResponsible = false,
                isDefault = false,
                isCondition = true,
                constraintTypes = PrerequisiteOnly,
                prerequisitePositionIds = new[] { posBId }
            });
        Assert.Equal(HttpStatusCode.Conflict, chainAttempt.Status);

        // 创建用户并校验互斥、先决与责任人设置
        var u1 = await OrgConsoleTests.RequestAsync(admin, HttpMethod.Post, $"api/integrations/org-console/{tenant}/members",
            new { account = "cashier01", displayName = "张出纳", gender = "female", positionIds = new[] { posAId }, phone = "13800138001" });
        Assert.Equal(HttpStatusCode.OK, u1.Status);
        var u1Id = u1.Body.GetProperty("membershipId").GetGuid();

        // 互斥拦截：已持有 posA 不能同时持有 posB
        var mutexConflict = await OrgConsoleTests.RequestAsync(admin, HttpMethod.Put, $"api/integrations/org-console/{tenant}/members/{u1Id}/assignment",
            new { positionIds = new[] { posAId, posBId } });
        Assert.Equal(HttpStatusCode.Conflict, mutexConflict.Status);

        // 满足先决条件 posA，可同时持有 posA + posC，并设为岗位责任人
        var prereqOk = await OrgConsoleTests.RequestAsync(admin, HttpMethod.Put, $"api/integrations/org-console/{tenant}/members/{u1Id}/assignment",
            new { positionIds = new[] { posAId, posCId } });
        Assert.Equal(HttpStatusCode.OK, prereqOk.Status);
        Assert.Equal(HttpStatusCode.OK, (await OrgConsoleTests.RequestAsync(admin, HttpMethod.Post,
            $"api/integrations/org-console/{tenant}/positions/{posAId}/duty-user", new { membershipId = u1Id })).Status);

        // 4. 用户组新建、编辑、批量加人与移出
        var grp = await OrgConsoleTests.RequestAsync(admin, HttpMethod.Post, $"api/integrations/org-console/{tenant}/groups",
            new { name = "夜班应急组", sortOrder = 2, description = "车间值班组" });
        Assert.Equal(HttpStatusCode.OK, grp.Status);
        var grpId = grp.Body.GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.OK, (await OrgConsoleTests.RequestAsync(admin, HttpMethod.Put, $"api/integrations/org-console/{tenant}/groups/{grpId}",
            new { name = "总装夜班组", code = "yhz.night", sortOrder = 1, description = "总装车间值班" })).Status);
        Assert.Equal(HttpStatusCode.OK, (await OrgConsoleTests.RequestAsync(admin, HttpMethod.Post, $"api/integrations/org-console/{tenant}/groups/{grpId}/members",
            new { membershipIds = new[] { u1Id } })).Status);
        var grpMembers = await OrgConsoleTests.RequestAsync(admin, HttpMethod.Get, $"api/integrations/org-console/{tenant}/members?groupId={grpId}");
        Assert.Single(grpMembers.Body.GetProperty("items").EnumerateArray());
        Assert.Equal(HttpStatusCode.OK, (await OrgConsoleTests.RequestAsync(admin, HttpMethod.Post, $"api/integrations/org-console/{tenant}/groups/{grpId}/members/remove",
            new { membershipIds = new[] { u1Id } })).Status);

        // 5. 三步法批量导入预览、混合成功/失败提交与导出校验
        var preview = await OrgConsoleTests.RequestAsync(admin, HttpMethod.Post, $"api/integrations/org-console/{tenant}/import/preview",
            new
            {
                type = "user",
                rows = new object[]
                {
                    new { account = "impuser01", displayName = "导入员工一", gender = "男", position = "出纳岗", status = "启用" },
                    new { account = "", displayName = "缺账号异常行", gender = "女", status = "启用" }
                }
            });
        Assert.Equal(HttpStatusCode.OK, preview.Status);
        Assert.Equal(2, preview.Body.GetProperty("total").GetInt32());

        var commit = await OrgConsoleTests.RequestAsync(admin, HttpMethod.Post, $"api/integrations/org-console/{tenant}/import/commit",
            new
            {
                type = "user",
                rows = new object[]
                {
                    new { account = "impuser01", displayName = "导入员工一", gender = "男", position = "出纳岗", status = "启用" },
                    new { account = "", displayName = "缺账号异常行", gender = "女", status = "启用" }
                }
            });
        Assert.Equal(HttpStatusCode.OK, commit.Status);
        Assert.Equal(1, commit.Body.GetProperty("resultType").GetInt32());
        Assert.Equal(1, commit.Body.GetProperty("successCount").GetInt32());
        Assert.Equal(1, commit.Body.GetProperty("failCount").GetInt32());

        var exportedPos = await OrgConsoleTests.RequestAsync(admin, HttpMethod.Get, $"api/integrations/org-console/{tenant}/export/position");
        Assert.Equal(HttpStatusCode.OK, exportedPos.Status);
        Assert.All(exportedPos.Body.GetProperty("rows").EnumerateArray(), r => Assert.NotEqual("默认岗位", r.GetProperty("name").GetString()));

        var exportedUsers = await OrgConsoleTests.RequestAsync(admin, HttpMethod.Get, $"api/integrations/org-console/{tenant}/export/user?fields=account,displayName,gender");
        Assert.Equal(HttpStatusCode.OK, exportedUsers.Status);
        Assert.True(exportedUsers.Body.GetProperty("rows")[0].TryGetProperty("account", out _));
        Assert.False(exportedUsers.Body.GetProperty("rows")[0].TryGetProperty("postalAddress", out _));
    }

    [Fact]
    public async Task 用户档案_改密解锁_外部账号解绑_禁用成员工作交接_角色与身份约束闭环()
    {
        await using var host = await OrgConsoleTests.Start(postgres);
        var (tenant, _, admin) = await OrgConsoleTests.AdminAsync(host);
        var root = await OrgConsoleTests.RootAsync(admin, tenant);

        var pos = await OrgConsoleTests.RequestAsync(admin, HttpMethod.Post, $"api/integrations/org-console/{tenant}/positions",
            new { organizationId = root, name = "工艺开发岗", code = "pos.dev" });
        var posId = pos.Body.GetProperty("id").GetGuid();

        var rbac = await OrgConsoleTests.RequestAsync(admin, HttpMethod.Get, $"api/integrations/org-console/{tenant}/rbac");
        var devRoleId = rbac.Body.GetProperty("roles").EnumerateArray()
            .Single(r => r.GetProperty("code").GetString() == "role.developer").GetProperty("id").GetGuid();
        var adminStanding = rbac.Body.GetProperty("identities").EnumerateArray()
            .Single(i => i.GetProperty("code").GetString() == "standing.admin");
        var adminStandingId = adminStanding.GetProperty("id").GetGuid();
        var lockedRoleId = adminStanding.GetProperty("lockedRoleIds")[0].GetGuid();

        // 内置身份同名角色锁定不可移除，也不可删除内置身份
        Assert.Equal(HttpStatusCode.Conflict, (await OrgConsoleTests.RequestAsync(admin, HttpMethod.Post,
            $"api/integrations/org-console/{tenant}/rbac/identities/{adminStandingId}/objects/remove",
            new { objectType = "role", ids = new[] { lockedRoleId } })).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await OrgConsoleTests.RequestAsync(admin, HttpMethod.Delete,
            $"api/integrations/org-console/{tenant}/rbac/identities/{adminStandingId}")).Status);

        // 创建移交人与同岗开发者接收人
        var uFrom = await OrgConsoleTests.RequestAsync(admin, HttpMethod.Post, $"api/integrations/org-console/{tenant}/members",
            new { account = "engineer01", displayName = "李工程师", positionIds = new[] { posId }, roleIds = new[] { devRoleId }, nation = "汉族", education = "硕士" });
        var fromId = uFrom.Body.GetProperty("membershipId").GetGuid();
        var fromPersonId = uFrom.Body.GetProperty("personId").GetGuid();

        var uTo = await OrgConsoleTests.RequestAsync(admin, HttpMethod.Post, $"api/integrations/org-console/{tenant}/members",
            new { account = "engineer02", displayName = "王接手人", positionIds = new[] { posId }, roleIds = new[] { devRoleId } });
        var toId = uTo.Body.GetProperty("membershipId").GetGuid();

        // 23 项完整资料读取与更新
        var detail = await OrgConsoleTests.RequestAsync(admin, HttpMethod.Get, $"api/integrations/org-console/{tenant}/members/{fromId}");
        Assert.Equal(HttpStatusCode.OK, detail.Status);
        Assert.Equal("硕士", detail.Body.GetProperty("profile").GetProperty("education").GetString());

        var updated = await OrgConsoleTests.RequestAsync(admin, HttpMethod.Put, $"api/integrations/org-console/{tenant}/members/{fromId}",
            new { displayName = "李高工", postalAddress = "工业园区 18 号", emergencyContact = "李家属", status = "locked" });
        Assert.Equal(HttpStatusCode.OK, updated.Status);
        Assert.Equal("locked", updated.Body.GetProperty("summary").GetProperty("status").GetString());

        // 解除锁定与重置密码
        Assert.Equal(HttpStatusCode.OK, (await OrgConsoleTests.RequestAsync(admin, HttpMethod.Post,
            $"api/integrations/org-console/{tenant}/members/{fromId}/unlock")).Status);
        Assert.Equal(HttpStatusCode.NoContent, (await OrgConsoleTests.RequestAsync(admin, HttpMethod.Post,
            $"api/integrations/org-console/{tenant}/members/{fromId}/reset-password",
            new { newPassword = "NewPassword@2026", confirmPassword = "NewPassword@2026" })).Status);

        // 社交外部身份查询与解绑
        var bindingId = Guid.CreateVersion7();
        await host.Exec(
            $"INSERT INTO {IdentityDbContext.Schema}.external_identities (id, tenant_id, membership_id, person_id, connector_id, subject, created_at, is_deleted) VALUES (@id, @tenant, @member, @person, 'wechat', 'wx_openid_test_01', NOW(), FALSE)",
            ("id", bindingId), ("tenant", tenant.ToString("D")), ("member", fromId), ("person", fromPersonId));

        var socials = await OrgConsoleTests.RequestAsync(admin, HttpMethod.Get, $"api/integrations/org-console/{tenant}/members/{fromId}/socials");
        Assert.Contains(socials.Body.GetProperty("items").EnumerateArray(), x => x.GetProperty("bound").GetBoolean());
        Assert.Equal(HttpStatusCode.NoContent, (await OrgConsoleTests.RequestAsync(admin, HttpMethod.Delete,
            $"api/integrations/org-console/{tenant}/members/{fromId}/socials/{bindingId}")).Status);

        // 启用状态下禁止发起工作交接；禁用后允许查询候选人并完成工作与应用交接
        Assert.Equal(HttpStatusCode.Conflict, (await OrgConsoleTests.RequestAsync(admin, HttpMethod.Get,
            $"api/integrations/org-console/{tenant}/members/{fromId}/handover")).Status);

        await OrgConsoleTests.RequestAsync(admin, HttpMethod.Put, $"api/integrations/org-console/{tenant}/members/{fromId}",
            new { displayName = "李高工", status = "disabled" });

        var handoverPreview = await OrgConsoleTests.RequestAsync(admin, HttpMethod.Get, $"api/integrations/org-console/{tenant}/members/{fromId}/handover");
        Assert.Equal(HttpStatusCode.OK, handoverPreview.Status);
        Assert.True(handoverPreview.Body.GetProperty("isAppShow").GetBoolean());
        var flowItem = handoverPreview.Body.GetProperty("flows")[0].GetProperty("id").GetString()!;
        var appItem = handoverPreview.Body.GetProperty("apps")[0].GetProperty("id").GetString()!;

        var handoverDone = await OrgConsoleTests.RequestAsync(admin, HttpMethod.Post, $"api/integrations/org-console/{tenant}/members/{fromId}/handover",
            new
            {
                handoverMemberId = toId,
                appHandoverMemberId = toId,
                flowIds = new[] { flowItem },
                appIds = new[] { appItem }
            });
        Assert.Equal(HttpStatusCode.OK, handoverDone.Status);
    }

    [Fact]
    public async Task 多维权限层级收敛与级联裁剪_权限集合祖先补齐_菜单资源与交并集权限透视闭环()
    {
        await using var host = await OrgConsoleTests.Start(postgres);
        var (tenant, _, admin) = await OrgConsoleTests.AdminAsync(host);
        var root = await OrgConsoleTests.RootAsync(admin, tenant);

        var dept = await OrgConsoleTests.RequestAsync(admin, HttpMethod.Post, $"api/integrations/org-console/{tenant}/orgs",
            new { parentId = root, orgType = "dept", name = "机加车间" });
        var deptId = dept.Body.GetProperty("id").GetGuid();

        var subDept = await OrgConsoleTests.RequestAsync(admin, HttpMethod.Post, $"api/integrations/org-console/{tenant}/orgs",
            new { parentId = deptId, orgType = "dept", name = "数控班组" });
        var subDeptId = subDept.Body.GetProperty("id").GetGuid();

        var pos = await OrgConsoleTests.RequestAsync(admin, HttpMethod.Post, $"api/integrations/org-console/{tenant}/positions",
            new { organizationId = subDeptId, name = "数控操作岗" });
        var posId = pos.Body.GetProperty("id").GetGuid();

        // 1. 动作管理与菜单四类子资源（动作导入、主/副/子表字段、嵌套条件数据权限方案、.bm 导出与追加导入）
        var customAct = await OrgConsoleTests.RequestAsync(admin, HttpMethod.Post, $"api/integrations/org-console/{tenant}/rbac/actions",
            new { name = "质检签字", code = "btn_qc_sign", description = "工序质检电子签章" });
        Assert.Equal(HttpStatusCode.OK, customAct.Status);
        var customActId = customAct.Body.GetProperty("id").GetGuid();

        Assert.Equal(HttpStatusCode.OK, (await OrgConsoleTests.RequestAsync(admin, HttpMethod.Post,
            $"api/integrations/org-console/{tenant}/rbac/menus/app-daily-report/buttons/import-actions",
            new { actionIds = new[] { customActId } })).Status);

        Assert.Equal(HttpStatusCode.OK, (await OrgConsoleTests.RequestAsync(admin, HttpMethod.Post,
            $"api/integrations/org-console/{tenant}/rbac/menus/app-daily-report/forms/batch",
            new
            {
                items = new object[]
                {
                    new { name = "工序明细工时", code = "work_hours", bindTable = "mfg_daily_items", fieldRule = 2, childTableKey = "tableFieldItems", fieldType = "number" }
                }
            })).Status);

        var customScheme = await OrgConsoleTests.RequestAsync(admin, HttpMethod.Post,
            $"api/integrations/org-console/{tenant}/rbac/menus/app-daily-report/data-schemes",
            new
            {
                code = "pos_and_sub_scheme",
                name = "本岗位及下属数据",
                matchLogic = "and",
                groups = new object[]
                {
                    new
                    {
                        logic = "and",
                        conditions = new object[]
                        {
                            new { field = "position_id", fieldName = "填报岗位", fieldType = "position", symbol = "in", valueType = "systemVar", value = "@positionAndProgeny" }
                        }
                    }
                }
            });
        Assert.Equal(HttpStatusCode.OK, customScheme.Status);
        var posSchemeId = customScheme.Body.GetProperty("id").GetGuid().ToString("D");
        Assert.Contains("当前用户所属岗位及子孙岗位", customScheme.Body.GetProperty("conditionText").GetString(), StringComparison.Ordinal);

        // 菜单导出 .bm 并在冲突追加模式下导入生成副本
        var exportedMenu = await OrgConsoleTests.RequestAsync(admin, HttpMethod.Get, $"api/integrations/org-console/{tenant}/rbac/menus/app-daily-report/export");
        Assert.Equal(HttpStatusCode.OK, exportedMenu.Status);
        var importedCopy = await OrgConsoleTests.RequestAsync(admin, HttpMethod.Post, $"api/integrations/org-console/{tenant}/rbac/menus/import",
            new { parentId = "app-dir-mfg-web", conflictMode = "append", systemScope = "app", appCode = "prod_collab", appName = "生产协同应用", category = "Web", template = exportedMenu.Body.GetProperty("menu") });
        Assert.Equal(HttpStatusCode.OK, importedCopy.Status);
        Assert.Contains(".副本", importedCopy.Body.GetProperty("name").GetString(), StringComparison.Ordinal);

        // 2. 权限管理：自顶向下收敛上限与向下级联裁剪
        await OrgConsoleTests.RequestAsync(admin, HttpMethod.Put, $"api/integrations/org-console/{tenant}/rbac/authorize/org/{deptId}",
            new { menuIds = DeptFullMenus, dataSchemeIds = new[] { posSchemeId } });

        // 子组织试图越权勾选父组织未拥有的 roles，自动按父级天花板收敛剔除
        var subSaved = await OrgConsoleTests.RequestAsync(admin, HttpMethod.Put, $"api/integrations/org-console/{tenant}/rbac/authorize/org/{subDeptId}",
            new { menuIds = SubEscalatedMenus, dataSchemeIds = new[] { posSchemeId } });
        Assert.Equal(HttpStatusCode.OK, subSaved.Status);
        var subMenus = subSaved.Body.GetProperty("grant").GetProperty("menuIds").EnumerateArray().Select(x => x.GetString()).ToArray();
        Assert.DoesNotContain("roles", subMenus);
        Assert.Contains("users", subMenus);

        await OrgConsoleTests.RequestAsync(admin, HttpMethod.Put, $"api/integrations/org-console/{tenant}/rbac/authorize/position/{posId}",
            new { menuIds = DeptFullMenus, dataSchemeIds = new[] { posSchemeId } });

        // 父组织取消 users 权限 -> 自动向下递归裁剪子组织 subDept 与下属岗位 pos 的 users 权限！
        await OrgConsoleTests.RequestAsync(admin, HttpMethod.Put, $"api/integrations/org-console/{tenant}/rbac/authorize/org/{deptId}",
            new { menuIds = DeptPrunedMenus, dataSchemeIds = new[] { posSchemeId } });

        var posAuthAfterPrune = await OrgConsoleTests.RequestAsync(admin, HttpMethod.Get, $"api/integrations/org-console/{tenant}/rbac/authorize/position/{posId}");
        var posMenusAfterPrune = posAuthAfterPrune.Body.GetProperty("grant").GetProperty("menuIds").EnumerateArray().Select(x => x.GetString()).ToArray();
        Assert.DoesNotContain("users", posMenusAfterPrune);
        Assert.Contains("app-daily-report", posMenusAfterPrune);

        // 3. 权限集合：配置权限、复制副本、授权给深层岗位并自动向上补齐祖先组织链路！
        var pg = await OrgConsoleTests.RequestAsync(admin, HttpMethod.Post, $"api/integrations/org-console/{tenant}/rbac/permission-groups",
            new { name = "车间看板权限包", description = "统一授予产线看板权限" });
        var pgId = pg.Body.GetProperty("id").GetGuid();
        await OrgConsoleTests.RequestAsync(admin, HttpMethod.Put, $"api/integrations/org-console/{tenant}/rbac/authorize/permissionGroup/{pgId}",
            new { menuIds = YieldBoardMenus });

        var copiedPg = await OrgConsoleTests.RequestAsync(admin, HttpMethod.Post, $"api/integrations/org-console/{tenant}/rbac/permission-groups/{pgId}/copy");
        Assert.Equal(HttpStatusCode.OK, copiedPg.Status);

        await OrgConsoleTests.RequestAsync(admin, HttpMethod.Put, $"api/integrations/org-console/{tenant}/rbac/permission-groups/{pgId}/targets",
            new { targets = new object[] { new { targetType = "position", targetId = posId, targetName = "数控操作岗" } } });

        // 验证祖先组织 deptId 与 subDeptId 也已自动补齐 app-yield-board
        var deptAfterBackfill = await OrgConsoleTests.RequestAsync(admin, HttpMethod.Get, $"api/integrations/org-console/{tenant}/rbac/authorize/org/{deptId}");
        Assert.Contains("app-yield-board", deptAfterBackfill.Body.GetProperty("grant").GetProperty("menuIds").EnumerateArray().Select(x => x.GetString()));

        // 4. 用户最终权限透视：验证组织自身权限不泄漏给员工，岗位权限与用户角色数据方案按“同主体 AND、跨主体 OR”合并
        var dailyMenu = posAuthAfterPrune.Body.GetProperty("menus").EnumerateArray().Single(m => m.GetProperty("id").GetString() == "app-daily-report");
        var selfSchemeId = dailyMenu.GetProperty("dataSchemes").EnumerateArray()
            .Single(s => s.GetProperty("code").GetString() == "self_only").GetProperty("id").GetGuid().ToString("D");

        var customUserRole = await OrgConsoleTests.RequestAsync(admin, HttpMethod.Post, $"api/integrations/org-console/{tenant}/rbac/roles",
            new { name = "日报填报员角色", category = "user" });
        var customUserRoleId = customUserRole.Body.GetProperty("id").GetGuid();
        await OrgConsoleTests.RequestAsync(admin, HttpMethod.Put, $"api/integrations/org-console/{tenant}/rbac/authorize/role/{customUserRoleId}",
            new { menuIds = DailyReportMenus, dataSchemeIds = new[] { selfSchemeId } });

        // 新建自定义身份聚合该岗位与角色，验证身份收敛与跨主体 OR 数据方案表达式
        var customIdentity = await OrgConsoleTests.RequestAsync(admin, HttpMethod.Post, $"api/integrations/org-console/{tenant}/rbac/identities",
            new { name = "数控班组作业员", roleIds = new[] { customUserRoleId }, positionIds = new[] { posId } });
        var customIdentityId = customIdentity.Body.GetProperty("id").GetGuid();

        var worker = await OrgConsoleTests.RequestAsync(admin, HttpMethod.Post, $"api/integrations/org-console/{tenant}/members",
            new { account = "cncworker01", displayName = "赵数控", positionIds = new[] { posId }, roleIds = new[] { customUserRoleId } });
        var workerId = worker.Body.GetProperty("membershipId").GetGuid();
        await OrgConsoleTests.RequestAsync(admin, HttpMethod.Put, $"api/integrations/org-console/{tenant}/members/{workerId}",
            new { displayName = "赵数控", standingId = customIdentityId, appStandingId = customIdentityId });

        var perms = await OrgConsoleTests.RequestAsync(admin, HttpMethod.Get, $"api/integrations/org-console/{tenant}/members/{workerId}/permissions");
        Assert.Equal(HttpStatusCode.OK, perms.Status);
        var plan = perms.Body.GetProperty("dataScopePlans").EnumerateArray().Single(p => p.GetProperty("menuId").GetString() == "app-daily-report");
        Assert.False(plan.GetProperty("allData").GetBoolean());
        var expr = plan.GetProperty("expression").GetString()!;
        Assert.Contains("数控操作岗", expr, StringComparison.Ordinal);
        Assert.Contains("或", expr, StringComparison.Ordinal);
        Assert.Contains("日报填报员角色", expr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task 应用中心注册_官方OTA空间级隔离_普通成员默认仅客户端权限与控制台访问门禁()
    {
        await using var host = await OrgConsoleTests.Start(postgres);
        var (tenant, _, admin) = await OrgConsoleTests.AdminAsync(host);
        var root = await OrgConsoleTests.RootAsync(admin, tenant);

        // 1. 应用中心默认包含 mainSystem、dsh_client 与默认未开通的官方应用 ota_market（含 7 菜单 + 13 按钮）
        var appsRes = await OrgConsoleTests.RequestAsync(admin, HttpMethod.Get, $"api/integrations/org-console/{tenant}/apps");
        Assert.Equal(HttpStatusCode.OK, appsRes.Status);
        var apps = appsRes.Body.GetProperty("items").EnumerateArray().ToArray();
        var otaApp = apps.Single(a => a.GetProperty("code").GetString() == "ota_market");
        Assert.False(otaApp.GetProperty("enabled").GetBoolean());
        Assert.True(otaApp.GetProperty("operatorControlled").GetBoolean());
        Assert.Equal("builtin_plugin", otaApp.GetProperty("deliveryMode").GetString());
        Assert.Equal("embed_menu", otaApp.GetProperty("openMode").GetString());
        Assert.Equal("/admin/?app=ota_market&section=ota-overview", otaApp.GetProperty("entryUrl").GetString());
        Assert.Equal(7, otaApp.GetProperty("menuCount").GetInt32());
        Assert.Equal(13, otaApp.GetProperty("buttonCount").GetInt32());

        // 租户空间管理员禁止自行开启平台运营管控的官方应用 ota_market
        var illegalEnable = await OrgConsoleTests.RequestAsync(admin, HttpMethod.Put,
            $"api/integrations/org-console/{tenant}/apps/ota_market",
            new { name = "OTA 软件市场", enabled = true });
        Assert.Equal(HttpStatusCode.Forbidden, illegalEnable.Status);
        Assert.Equal("AUTHZ_DENIED", illegalEnable.Body.GetProperty("code").GetString());

        // 2. 新建外部业务应用 mes_prod，并在该应用下创建 Web 页面类型（type=2）菜单
        var mesApp = await OrgConsoleTests.RequestAsync(admin, HttpMethod.Post,
            $"api/integrations/org-console/{tenant}/apps",
            new { code = "mes_prod", name = "MES 制造执行系统", kind = "external", entryUrl = "https://mes.example.test", accessPolicy = "role_granted" });
        Assert.Equal(HttpStatusCode.OK, mesApp.Status);

        var mesPage = await OrgConsoleTests.RequestAsync(admin, HttpMethod.Post,
            $"api/integrations/org-console/{tenant}/rbac/menus",
            new { systemScope = "app", appCode = "mes_prod", appName = "MES 制造执行系统", category = "Web", name = "工单执行看板", code = "mes.workorder", icon = "bi:grid-fill", type = 2, urlAddress = "mes/workorder", pageAddress = "views/mes/workorder" });
        Assert.Equal(HttpStatusCode.OK, mesPage.Status);

        // 3. 预置「使用者」角色默认仅拥有 DSH 客户端权限，不含任何平台管理后台（mainSystem）菜单
        var rbac = await OrgConsoleTests.RequestAsync(admin, HttpMethod.Get, $"api/integrations/org-console/{tenant}/rbac");
        var memberRole = rbac.Body.GetProperty("roles").EnumerateArray().Single(r => r.GetProperty("code").GetString() == "role.space_member");
        var memberMenus = memberRole.GetProperty("menuIds").EnumerateArray().Select(x => x.GetString()!).ToArray();
        Assert.Contains("dsh-chat", memberMenus);
        Assert.DoesNotContain("home", memberMenus);
        Assert.DoesNotContain("agent-services", memberMenus);

        // 4. 新建普通员工（默认绑定「使用者」权限）：console-access 返回 allowed=false 且列出 dsh_client，管理接口返回 403
        var empCreated = await OrgConsoleTests.RequestAsync(admin, HttpMethod.Post,
            $"api/integrations/org-console/{tenant}/members",
            new { account = "worker_dsh_01", displayName = "王操作员", organizationId = root });
        Assert.Equal(HttpStatusCode.OK, empCreated.Status);
        var empPersonId = empCreated.Body.GetProperty("personId").GetGuid();
        var empMemberId = empCreated.Body.GetProperty("membershipId").GetGuid();

        var empBrowser = host.NewBrowser();
        OrgConsoleTests.Authenticate(empBrowser.Http, ConnectionHarness.MakePrincipal(
            empPersonId.ToString("D"), tenant.ToString("D"),
            Kun.Security.PrincipalKind.User, empMemberId.ToString("D"), Guid.NewGuid()));

        var adminAccess = await OrgConsoleTests.RequestAsync(admin, HttpMethod.Get, "api/integrations/console-access");
        Assert.Equal(HttpStatusCode.OK, adminAccess.Status);
        Assert.True(adminAccess.Body.GetProperty("allowed").GetBoolean());

        var empAccess = await OrgConsoleTests.RequestAsync(empBrowser.Http, HttpMethod.Get, "api/integrations/console-access");
        Assert.Equal(HttpStatusCode.OK, empAccess.Status);
        Assert.False(empAccess.Body.GetProperty("allowed").GetBoolean());
        var empApps = empAccess.Body.GetProperty("authorizedApps").EnumerateArray().Select(a => a.GetProperty("code").GetString()).ToArray();
        Assert.Contains("dsh_client", empApps);
        Assert.DoesNotContain("ota_market", empApps);

        var empForbiddenDir = await OrgConsoleTests.RequestAsync(empBrowser.Http, HttpMethod.Get, $"api/integrations/org-console/{tenant}/directory");
        Assert.Equal(HttpStatusCode.Forbidden, empForbiddenDir.Status);

        // 5. 平台运营超管一键安装启用 ota_market（并支持切换 openMode），向「使用者」角色授予 ota_market 后普通成员免登进入系统插件菜单（hasConsoleMenus=false）
        using (var opScope = host.Services.CreateScope())
        {
            var svc = opScope.ServiceProvider.GetRequiredService<IdentityAccountGate>().Service!.OrgConsole!;
            var installedObj = await svc.SaveAppAsync(
                tenant,
                actor: "ops-superadmin",
                isPlatformOperator: true,
                routeCode: "ota_market",
                input: new OrgApplicationInput("ota_market", "OTA 软件市场", null, null, null, null, null, true, null, null, null, null, null, "new_tab", null),
                ct: TestContext.Current.CancellationToken);
            using var installedDoc = System.Text.Json.JsonSerializer.SerializeToDocument(installedObj, OrgConsoleService.Json);
            Assert.True(installedDoc.RootElement.GetProperty("enabled").GetBoolean());
            Assert.Equal("new_tab", installedDoc.RootElement.GetProperty("openMode").GetString());
        }

        var otaMenusRes = await OrgConsoleTests.RequestAsync(admin, HttpMethod.Get, $"api/integrations/org-console/{tenant}/rbac/menus?appCode=ota_market");
        Assert.Equal(HttpStatusCode.OK, otaMenusRes.Status);
        var releasePublishBtnId = otaMenusRes.Body.GetProperty("items").EnumerateArray()
            .Single(m => m.GetProperty("code").GetString() == "ota.apps")
            .GetProperty("buttons").EnumerateArray()
            .Single(b => b.GetProperty("code").GetString() == "release.publish")
            .GetProperty("id").GetString()!;

        var memberRoleId = memberRole.GetProperty("id").GetString()!;
        var grantOta = await OrgConsoleTests.RequestAsync(admin, HttpMethod.Put,
            $"api/integrations/org-console/{tenant}/rbac/authorize/role/{memberRoleId}",
            new
            {
                menuIds = OtaRoleMenus,
                buttonIds = new[] { releasePublishBtnId },
                columnIds = Array.Empty<string>(),
                formIds = Array.Empty<string>(),
                dataSchemeIds = Array.Empty<string>(),
                agentServiceIds = Array.Empty<string>(),
                appCodes = OtaRoleApps,
            });
        Assert.Equal(HttpStatusCode.OK, grantOta.Status);

        var empWithOta = await OrgConsoleTests.RequestAsync(empBrowser.Http, HttpMethod.Get, "api/integrations/console-access");
        Assert.Equal(HttpStatusCode.OK, empWithOta.Status);
        Assert.True(empWithOta.Body.GetProperty("allowed").GetBoolean());
        Assert.False(empWithOta.Body.GetProperty("hasConsoleMenus").GetBoolean());
        var empOtaEntry = empWithOta.Body.GetProperty("authorizedApps").EnumerateArray()
            .Single(a => a.GetProperty("code").GetString() == "ota_market");
        Assert.Equal("builtin_plugin", empOtaEntry.GetProperty("deliveryMode").GetString());
        Assert.Equal("new_tab", empOtaEntry.GetProperty("openMode").GetString());
        Assert.Equal(2, empOtaEntry.GetProperty("menus").GetArrayLength());

        var sameOriginPerms = await OrgConsoleTests.RequestAsync(empBrowser.Http, HttpMethod.Get, "api/integrations/apps/ota_market/me/permissions");
        Assert.Equal(HttpStatusCode.OK, sameOriginPerms.Status);
        Assert.Contains("release.publish", sameOriginPerms.Body.GetProperty("buttons").EnumerateArray().Select(x => x.GetString()));

        // 6. 外部应用实时权限快照接口未带 Bearer 令牌时返回 401 UNAUTHENTICATED
        var unauthSnap = await OrgConsoleTests.RequestAsync(host.NewBrowser().Http, HttpMethod.Get, "api/identity/apps/ota_market/me/permissions");
        Assert.Equal(HttpStatusCode.Unauthorized, unauthSnap.Status);
        Assert.Equal("UNAUTHENTICATED", unauthSnap.Body.GetProperty("code").GetString());

        // 7. 最低配置底座菜单隔离、单机运行日志接口与应用内独立自授权（ai_gateway / intelligence_center）不干扰其他应用权限
        var sysMenus = await OrgConsoleTests.RequestAsync(admin, HttpMethod.Get, $"api/integrations/org-console/{tenant}/rbac/menus?appCode=mainSystem");
        Assert.Equal(HttpStatusCode.OK, sysMenus.Status);
        var sysMenuIds = sysMenus.Body.GetProperty("items").EnumerateArray().Select(m => m.GetProperty("id").GetString()).ToArray();
        Assert.Contains("home", sysMenuIds);
        Assert.Contains("app-center", sysMenuIds);
        Assert.Contains("audit-notify", sysMenuIds);
        Assert.DoesNotContain("dir-intelligence", sysMenuIds);
        Assert.DoesNotContain("models", sysMenuIds);
        Assert.DoesNotContain("agent-services", sysMenuIds);

        var runtimeLogs = await OrgConsoleTests.RequestAsync(admin, HttpMethod.Get, "api/integrations/audit/runtime-logs?limit=20");
        // 进程级日志需要独立的平台运营身份，成功路径由真实网关与引导集成测试覆盖。
        Assert.Equal(HttpStatusCode.Forbidden, runtimeLogs.Status);
        Assert.Equal("AUTHZ_DENIED", runtimeLogs.Body.GetProperty("code").GetString());
        var tenantAudit = await OrgConsoleTests.RequestAsync(admin, HttpMethod.Get, "api/integrations/audit/overview");
        Assert.Equal(HttpStatusCode.OK, tenantAudit.Status);

        using (var opScope2 = host.Services.CreateScope())
        {
            var svc = opScope2.ServiceProvider.GetRequiredService<IdentityAccountGate>().Service!.OrgConsole!;
            await svc.SaveAppAsync(tenant, "ops-superadmin", true, "ai_gateway",
                new OrgApplicationInput("ai_gateway", "统一模型网关", null, null, null, null, null, true, null, null, null, null, null, "embed_menu", null),
                TestContext.Current.CancellationToken);
        }

        var computeGrantsInitial = await OrgConsoleTests.RequestAsync(admin, HttpMethod.Get, $"api/integrations/org-console/{tenant}/apps/ai_gateway/grants");
        Assert.Equal(HttpStatusCode.OK, computeGrantsInitial.Status);
        Assert.Equal(7, computeGrantsInitial.Body.GetProperty("menus").GetArrayLength());

        var saveComputeGrant = await OrgConsoleTests.RequestAsync(admin, HttpMethod.Put,
            $"api/integrations/org-console/{tenant}/apps/ai_gateway/grants",
            new
            {
                roleId = Guid.Parse(memberRoleId),
                appAuthorized = true,
                menuCodes = ComputeGrantMenus,
                buttonCodes = ComputeGrantButtons
            });
        Assert.Equal(HttpStatusCode.OK, saveComputeGrant.Status);
        var updatedMemberEntry = saveComputeGrant.Body.GetProperty("roles").EnumerateArray()
            .Single(r => r.GetProperty("roleCode").GetString() == "role.space_member");
        Assert.True(updatedMemberEntry.GetProperty("appAuthorized").GetBoolean());
        Assert.Contains("inference.models", updatedMemberEntry.GetProperty("menuCodes").EnumerateArray().Select(x => x.GetString()));
        Assert.Contains("model.test", updatedMemberEntry.GetProperty("buttonCodes").EnumerateArray().Select(x => x.GetString()));

        // 验证统一模型网关应用内自授权生效的同时，原先授予给该角色的 ota_market 与 dsh_client 权限毫发无损
        var empComputePerms = await OrgConsoleTests.RequestAsync(empBrowser.Http, HttpMethod.Get, "api/integrations/apps/ai_gateway/me/permissions");
        Assert.Equal(HttpStatusCode.OK, empComputePerms.Status);
        Assert.Contains("inference.models", empComputePerms.Body.GetProperty("menus").EnumerateArray().Select(x => x.GetString()));
        Assert.Contains("model.test", empComputePerms.Body.GetProperty("buttons").EnumerateArray().Select(x => x.GetString()));

        var empOtaStillIntact = await OrgConsoleTests.RequestAsync(empBrowser.Http, HttpMethod.Get, "api/integrations/apps/ota_market/me/permissions");
        Assert.Equal(HttpStatusCode.OK, empOtaStillIntact.Status);
        Assert.Contains("release.publish", empOtaStillIntact.Body.GetProperty("buttons").EnumerateArray().Select(x => x.GetString()));
    }
}
