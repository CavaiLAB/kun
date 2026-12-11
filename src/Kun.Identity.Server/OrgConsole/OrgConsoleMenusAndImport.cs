using System.Globalization;
using System.Security.Cryptography;
using Kun.Errors;
using Microsoft.EntityFrameworkCore;

namespace Kun.Identity.Server;

internal sealed record MenuImportActionsInput(Guid[]? ActionIds);
internal sealed record MenuBatchFieldsInput(OrgMenuFieldInput[]? Items);

internal sealed record MenuTemplateBundle(
    string FormatVersion,
    OrgMenuItem Menu);

internal sealed record MenuTemplateImportInput(
    string? ParentId,
    string? ConflictMode,
    string? SystemScope,
    string? AppCode,
    string? AppName,
    string? Category,
    OrgMenuItem? Template);

internal sealed record BatchImportRequest(
    string? Type,
    Dictionary<string, string?>[]? Rows);

internal sealed partial class OrgConsoleService
{
    private static void SeedStandardMenus(OrgRbacDocument doc)
    {
        OrgMenuButton Btn(string code, string name, int order) =>
            new(Guid.CreateVersion7(), name, code, order, true, true, "");

        OrgMenuItem SysDir(string id, string name, string code, string icon, int order) =>
            new(id, null, "system", "mainSystem", "平台管理后台", "Web", name, code, icon, "#1664FF", 1, "", "", "_self", null, order, true, false, true, "", [], [], [], []);

        OrgMenuItem SysPage(string id, string parentId, string name, string code, string icon, string url, int order, params OrgMenuButton[] buttons) =>
            new(id, parentId, "system", "mainSystem", "平台管理后台", "Web", name, code, icon, "#1664FF", 2, url, "pages/" + id, "_self", null, order, true, false, true, "", [.. buttons], [], [], []);

        doc.Menus.AddRange([
            SysDir("dir-workbench", "工作台", "workbench", "LayoutDashboard", 1),
            SysPage("home", "dir-workbench", "概览", "home", "House", "admin/?section=home", 1,
                Btn("btn_refresh", "刷新", 1)),
            SysPage("app-center", "dir-workbench", "应用中心", "app-center", "AppWindow", "admin/?section=app-center", 2,
                Btn("btn_add", "新建应用", 1), Btn("btn_edit", "编辑应用", 2), Btn("btn_remove", "删除应用", 3)),

            SysDir("dir-intelligence", "智能中心", "intelligence", "Bot", 10),
            SysPage("agent-services", "dir-intelligence", "智能服务", "agent-services", "Bot", "admin/?section=agent-services", 1,
                Btn("btn_add", "新建服务", 1), Btn("btn_edit", "编辑服务", 2), Btn("btn_remove", "删除服务", 3)),
            SysPage("models", "dir-intelligence", "模型服务", "models", "Boxes", "admin/?section=models", 2,
                Btn("btn_add", "接入供应商", 1), Btn("btn_edit", "配置模型", 2), Btn("btn_remove", "移除模型", 3)),
            SysPage("mcp-services", "dir-intelligence", "MCP 服务", "mcp-services", "Plug", "admin/?section=mcp-services", 3,
                Btn("btn_add", "登记服务", 1), Btn("btn_edit", "策略锁定", 2), Btn("btn_remove", "删除服务", 3)),
            SysPage("plugins", "dir-intelligence", "插件市场", "plugins", "Puzzle", "admin/?section=plugins", 4,
                Btn("btn_import", "导入插件", 1), Btn("btn_approve", "审核上架", 2), Btn("btn_edit", "分发策略", 3)),

            SysDir("dir-permissions", "系统权限", "permission", "ShieldCheck", 20),
            SysPage("org-directory", "dir-permissions", "组织管理", "org.create", "Building2", "admin/?section=org-directory", 1,
                Btn("org.create", "新建组织", 1), Btn("org.edit", "编辑组织", 2), Btn("btn_remove", "删除组织", 3), Btn("btn_import", "导入", 4), Btn("btn_export", "导出", 5)),
            SysPage("users", "dir-permissions", "用户管理", "member.invite", "UsersRound", "admin/?section=users", 2,
                Btn("btn_add", "新建用户", 1), Btn("btn_edit", "编辑用户", 2), Btn("btn_remove", "删除用户", 3), Btn("member.invite", "发送邀请", 4), Btn("member.approve", "入组审批", 5), Btn("btn_import", "导入", 6), Btn("btn_export", "导出", 7)),
            SysPage("roles", "dir-permissions", "角色管理", "role.assign", "UserCog", "admin/?section=roles", 3,
                Btn("btn_add", "新建角色", 1), Btn("btn_edit", "编辑角色", 2), Btn("btn_remove", "删除角色", 3), Btn("role.assign", "分配成员", 4)),
            SysPage("identities", "dir-permissions", "身份管理", "permission.identity", "IdCard", "admin/?section=identities", 4,
                Btn("btn_add", "新建身份", 1), Btn("btn_edit", "编辑身份", 2), Btn("btn_remove", "删除身份", 3)),
            SysPage("permissions", "dir-permissions", "权限管理", "permission.authorize", "Lock", "admin/?section=permissions", 5,
                Btn("btn_edit", "保存授权", 1)),
            SysPage("permission-groups", "dir-permissions", "权限集合", "permission.group", "Shield", "admin/?section=permission-groups", 6,
                Btn("btn_add", "新建集合", 1), Btn("btn_edit", "配置权限", 2), Btn("role.assign", "授权对象", 3), Btn("btn_remove", "删除集合", 4)),
            SysPage("actions", "dir-permissions", "动作管理", "permission.action", "Workflow", "admin/?section=actions", 7,
                Btn("btn_add", "新建动作", 1), Btn("btn_edit", "编辑动作", 2), Btn("btn_remove", "删除动作", 3)),
            SysPage("menus", "dir-permissions", "菜单管理", "permission.menu", "FileCog", "admin/?section=menus", 8,
                Btn("btn_add", "新建菜单", 1), Btn("btn_edit", "编辑菜单", 2), Btn("btn_remove", "删除菜单", 3), Btn("btn_import", "导入模板", 4), Btn("btn_export", "导出模板", 5)),

            SysDir("dir-settings", "系统设置", "settings", "Settings", 30),
            SysPage("system-params", "dir-settings", "系统参数", "system-params", "Sliders", "admin/?section=system-params", 1,
                Btn("btn_edit", "保存参数", 1)),
            SysPage("system-strategy", "dir-settings", "系统策略", "system-strategy", "KeyRound", "admin/?section=system-strategy", 2,
                Btn("btn_edit", "保存策略", 1)),
            SysPage("auth-apps", "dir-settings", "应用接入", "auth-apps", "AppWindow", "admin/?section=auth-apps", 3,
                Btn("btn_add", "新建应用", 1), Btn("btn_edit", "编辑应用", 2), Btn("btn_remove", "删除应用", 3)),
            SysPage("integrations", "dir-settings", "消息与验证码", "integrations", "Mail", "admin/?section=integrations", 4,
                Btn("btn_edit", "配置通道", 1)),

            SysDir("dir-logs", "系统日志与消息", "logs", "FileClock", 40),
            SysPage("audit-notify", "dir-logs", "日志审计与消息", "audit-notify", "BellRing", "admin/?section=audit-notify", 1,
                Btn("audit.export", "导出审计", 1))
        ]);

        // 预置一套标准业务应用双端菜单样例，完整覆盖在线表单、流程、报表与四类子级权限资源
        var dailyFormFields = new List<OrgMenuField>
        {
            new(Guid.CreateVersion7(), "报工单号", "report_no", "mfg_daily_report", 0, null, "text", 1, true, true, "单据流水号"),
            new(Guid.CreateVersion7(), "所属车间组织", "organize_id", "mfg_daily_report", 0, null, "organize", 2, true, true, "归属组织节点"),
            new(Guid.CreateVersion7(), "填报岗位", "position_id", "mfg_daily_report", 0, null, "position", 3, true, true, "作业岗位"),
            new(Guid.CreateVersion7(), "班次合格产量", "qualified_qty", "mfg_daily_report", 0, null, "number", 4, true, false, "合格件数"),
            new(Guid.CreateVersion7(), "填报人", "creator_user_id", "mfg_daily_report", 0, null, "user", 5, true, true, "记录创建人"),
            new(Guid.CreateVersion7(), "填报日期", "report_date", "mfg_daily_report", 0, null, "date", 6, true, false, "生产归属日")
        };
        var dailyColumnFields = dailyFormFields.Select(f => f with { Id = Guid.CreateVersion7() }).ToList();
        var deptSchemeGroups = new[]
        {
            new OrgDataConditionGroup("and", [
                new OrgDataConditionRow("organize_id", "所属车间组织", "organize", "in", "systemVar", "@organizeAndProgeny")
            ])
        };
        var selfSchemeGroups = new[]
        {
            new OrgDataConditionGroup("and", [
                new OrgDataConditionRow("creator_user_id", "填报人", "user", "==", "systemVar", "@userId")
            ])
        };

        doc.Menus.AddRange([
            new("app-dir-mfg-web", null, "app", "prod_collab", "生产协同应用", "Web", "车间生产管理", "mfg.center", "Factory", "#0EA5E9", 1,
                "", "", "_self", null, 1, true, false, false, "生产车间 Web 业务目录", [], [], [], []),
            new("app-daily-report", "app-dir-mfg-web", "app", "prod_collab", "生产协同应用", "Web", "生产日报填报", "mfg.daily_report", "ClipboardList", "#0EA5E9", 3,
                "app/prod_collab/daily-report", "model/mfg.daily_report", "_self", "form.daily_report", 1, true, false, false, "每日班次产量与工时填报台账",
                [Btn("btn_add", "新增日报", 1), Btn("btn_edit", "编辑日报", 2), Btn("btn_remove", "删除日报", 3), Btn("btn_export", "导出台账", 4)],
                dailyColumnFields,
                dailyFormFields,
                [
                    new(Guid.CreateVersion7(), "all_data", "全部数据", true, "and", [], "全部数据（不限制行级范围）", true),
                    new(Guid.CreateVersion7(), "dept_and_sub", "本部门及子孙部门数据", false, "and", deptSchemeGroups, FormatConditionText("and", deptSchemeGroups), false),
                    new(Guid.CreateVersion7(), "self_only", "仅本人填报数据", false, "and", selfSchemeGroups, FormatConditionText("and", selfSchemeGroups), false)
                ]),
            new("app-stop-flow", "app-dir-mfg-web", "app", "prod_collab", "生产协同应用", "Web", "异常停机流转", "mfg.stop_flow", "GitBranch", "#F59E0B", 9,
                "app/prod_collab/stop-flow", "flow/mfg.stop_flow", "_self", "flow.stop_alert", 2, true, false, false, "设备异常停机上报与协同恢复流程",
                [Btn("btn_add", "发起流程", 1), Btn("btn_approve", "审批处理", 2), Btn("btn_detail", "流程跟踪", 3)],
                [
                    new(Guid.CreateVersion7(), "异常单号", "ticket_no", "mfg_stop_flow", 0, null, "text", 1, true, true, ""),
                    new(Guid.CreateVersion7(), "停机产线", "organize_id", "mfg_stop_flow", 0, null, "organize", 2, true, true, ""),
                    new(Guid.CreateVersion7(), "停机时长(分)", "downtime_minutes", "mfg_stop_flow", 0, null, "number", 3, true, false, "")
                ],
                [],
                [
                    new(Guid.CreateVersion7(), "all_data", "全部数据", true, "and", [], "全部数据（不限制行级范围）", true)
                ]),
            new("app-yield-board", "app-dir-mfg-web", "app", "prod_collab", "生产协同应用", "Web", "产线良率看板", "mfg.yield_board", "BarChart3", "#10B981", 10,
                "app/prod_collab/yield-board", "report/mfg.yield_board", "_self", "report.yield_kpi", 3, true, false, false, "车间实时良率统计报表", [], [], [], []),
            new("app-dir-mfg-mobile", null, "app", "prod_collab", "生产协同应用", "App", "移动车间作业", "mfg.mobile_dir", "Smartphone", "#6366F1", 1,
                "", "", "_self", null, 1, true, false, false, "移动端作业目录", [], [], [], []),
            new("app-mobile-report", "app-dir-mfg-mobile", "app", "prod_collab", "生产协同应用", "App", "移动端生产报工", "mfg.mobile_report", "FileCheck2", "#6366F1", 3,
                "pages/apply/dynamicModel/index?id=form.daily_report", "pages/apply/dynamicModel/index?id=form.daily_report", "_self", "form.daily_report", 1, true, false, false, "车间班组移动端快速报工",
                [Btn("btn_add", "提交报工", 1)], [], [], [])
        ]);

        EnsureBuiltinConsoleMenus(doc);
        EnsureDshClientMenus(doc);
        EnsureOtaMarketMenus(doc);
        EnsureClusterObservabilityMenus(doc);
    }

    private static void EnsureBuiltinConsoleMenus(OrgRbacDocument doc)
    {
        if (doc.Menus.All(m => m.Id != "app-center" && !(m.AppCode == "mainSystem" && m.Code == "app-center")))
        {
            var parentId = doc.Menus.Any(m => m.Id == "dir-workbench") ? "dir-workbench" : null;
            doc.Menus.Add(new(
                "app-center", parentId, "system", "mainSystem", "平台管理后台", "Web",
                "应用中心", "app-center", "AppWindow", "#1664FF", 2,
                "admin/?section=app-center", "pages/app-center", "_self", null, 2, true, false, true, "多端应用注册、企业空间开通与权限入口治理",
                [
                    new(Guid.CreateVersion7(), "新建应用", "btn_add", 1, true, true, ""),
                    new(Guid.CreateVersion7(), "编辑应用", "btn_edit", 2, true, true, ""),
                    new(Guid.CreateVersion7(), "删除应用", "btn_remove", 3, true, true, "")
                ], [], [], []));
        }
    }

    private static void EnsureDshClientMenus(OrgRbacDocument doc)
    {
        if (doc.Menus.Any(m => string.Equals(m.AppCode, "dsh_client", StringComparison.OrdinalIgnoreCase))) return;
        static OrgMenuButton DshBtn(string code, string name, int order) =>
            new(Guid.CreateVersion7(), name, code, order, true, true, "");

        doc.Menus.AddRange([
            new("dsh-dir-workspace", null, "app", "dsh_client", "DSH 客户端", "Web", "客户端工作区", "dsh.workspace", "bi:grid-1x2-fill", "#1664FF", 1,
                "", "", "_self", null, 1, true, false, true, "DSH 客户端核心工作区能力目录", [], [], [], []),
            new("dsh-chat", "dsh-dir-workspace", "app", "dsh_client", "DSH 客户端", "Web", "智能对话与协同", "dsh.chat", "bi:chat-dots-fill", "#1664FF", 2,
                "dsh/chat", "views/dsh/chat", "_self", null, 1, true, false, true, "多轮智能对话、文件上传与工作流会话",
                [DshBtn("dsh.session.create", "新建会话", 1), DshBtn("dsh.file.upload", "附件上传", 2)], [], [], []),
            new("dsh-agents", "dsh-dir-workspace", "app", "dsh_client", "DSH 客户端", "Web", "智能体服务调用", "dsh.agents", "bi:robot", "#1664FF", 2,
                "dsh/agents", "views/dsh/agents", "_self", null, 2, true, false, true, "企业已授权智能体与快捷流程调用",
                [DshBtn("dsh.agent.invoke", "调用智能体", 1)], [], [], []),
            new("dsh-mcp-tools", "dsh-dir-workspace", "app", "dsh_client", "DSH 客户端", "Web", "工具与连接器执行", "dsh.tools", "bi:plug-fill", "#1664FF", 2,
                "dsh/tools", "views/dsh/tools", "_self", null, 3, true, false, true, "受控连接器与外部工具能力调用",
                [DshBtn("dsh.tool.execute", "执行连接器工具", 1)], [], [], [])
        ]);
    }

    internal static void EnsureOtaMarketMenus(OrgRbacDocument doc)
    {
        var specs = new (string Id, string Name, string Code, string Icon, int Order, string Desc, (string Code, string Name)[] Buttons)[]
        {
            ("ota-overview", "总览", "ota.overview", "bi:speedometer2", 1, "OTA 分发态势与设备升级总览", []),
            ("ota-apps", "应用与版本", "ota.apps", "bi:box-seam-fill", 2, "安装包制品、版本发布、渠道灰度与签名管理", [
                ("app.manage", "应用与分发设置"),
                ("release.publish", "上传与发布版本"),
                ("release.revoke", "撤回与渠道灰度控制"),
                ("release.sign", "签名密钥与信任模式")
            ]),
            ("ota-bundles", "发布单", "ota.bundles", "bi:layers-fill", 3, "组合版本发布单编排、发布与撤回", [
                ("bundle.manage", "发布单增改发布与撤回")
            ]),
            ("ota-groups", "分组与部署", "ota.groups", "bi:diagram-3-fill", 4, "设备分组策略、维护时间窗与离线包导出", [
                ("fleet.deploy", "分组部署与维护时间窗"),
                ("offline.export", "导出与管理离线包")
            ]),
            ("ota-devices", "设备管理", "ota.devices", "bi:hdd-stack-fill", 5, "终端设备准入审批、远程控制、回滚与参数覆盖", [
                ("device.enroll", "设备接入令牌审批与吊销"),
                ("device.operate", "远程控制回滚与参数覆盖")
            ]),
            ("ota-operations", "操作记录", "ota.operations", "bi:journal-text", 6, "设备升级回执与运维操作记录查询导出", [
                ("operations.export", "导出操作记录")
            ]),
            ("ota-settings", "系统与审计", "ota.settings", "bi:shield-check", 7, "发布 API 密钥、通知目标与安全审计归档", [
                ("apikey.manage", "发布 API 密钥管理"),
                ("notify.manage", "通知目标管理"),
                ("audit.read", "审计日志核验归档与导出")
            ])
        };

        foreach (var spec in specs)
        {
            var existing = doc.Menus.FirstOrDefault(m =>
                m.Id == spec.Id ||
                (string.Equals(m.AppCode, "ota_market", StringComparison.OrdinalIgnoreCase) &&
                 string.Equals(m.Code, spec.Code, StringComparison.OrdinalIgnoreCase)));

            if (existing is null)
            {
                var buttons = spec.Buttons
                    .Select((b, idx) => new OrgMenuButton(Guid.CreateVersion7(), b.Name, b.Code, idx + 1, true, true, ""))
                    .ToList();
                doc.Menus.Add(new(
                    spec.Id, null, "app", "ota_market", "OTA 软件市场", "Web",
                    spec.Name, spec.Code, spec.Icon, "#1664FF", 2,
                    spec.Code.Replace('.', '/'), "views/" + spec.Code.Replace('.', '/'), "_self", null,
                    spec.Order, true, false, true, spec.Desc, buttons, [], [], []));
            }
            else
            {
                for (var i = 0; i < spec.Buttons.Length; i++)
                {
                    var (bCode, bName) = spec.Buttons[i];
                    if (existing.Buttons.All(b => !string.Equals(b.Code, bCode, StringComparison.OrdinalIgnoreCase)))
                    {
                        existing.Buttons.Add(new(Guid.CreateVersion7(), bName, bCode, i + 1, true, true, ""));
                    }
                }
            }
        }
    }

    internal static void EnsureClusterObservabilityMenus(OrgRbacDocument doc)
    {
        var specs = new (string Id, string Name, string Code, string Icon, int Order, string Desc, (string Code, string Name)[] Buttons)[]
        {
            ("obs-overview", "运行总览", "obs.overview", "bi:speedometer2", 1, "部署形态识别、集群与单机健康态势及可观测组件拓扑", []),
            ("obs-nodes", "节点与服务器", "obs.nodes", "bi:hdd-network-fill", 2, "K3s 节点与单机服务器硬件负载、Pod 分布、事件及调度控制", [
                ("node.cordon", "节点封锁与恢复调度")
            ]),
            ("obs-metrics", "指标监控", "obs.metrics", "bi:graph-up-arrow", 3, "Prometheus 核心指标、抓取目标状态与 Grafana 大盘联动", [
                ("metrics.query", "查询实时监控指标")
            ]),
            ("obs-logs", "日志中心", "obs.logs", "bi:journal-code", 4, "ELK 结构化日志检索、进程内 OTel 日志与链路关联排查", [
                ("logs.query", "检索结构化服务日志")
            ]),
            ("obs-traces", "全链路追踪", "obs.traces", "bi:diagram-3-fill", 5, "OpenTelemetry 分布式追踪瀑布图、慢调用与异常 Span 诊断", [
                ("traces.query", "查询全链路追踪 Span")
            ]),
            ("obs-settings", "监控配置", "obs.settings", "bi:sliders2", 6, "多版本监控栈部署预置状态、连接覆盖与组件连通性探测", [
                ("stack.probe", "探测监控组件连通性"),
                ("stack.manage", "调整监控组件连接配置")
            ])
        };

        foreach (var spec in specs)
        {
            var existing = doc.Menus.FirstOrDefault(m =>
                m.Id == spec.Id ||
                (string.Equals(m.AppCode, "k3s_observability", StringComparison.OrdinalIgnoreCase) &&
                 string.Equals(m.Code, spec.Code, StringComparison.OrdinalIgnoreCase)));

            if (existing is null)
            {
                var buttons = spec.Buttons
                    .Select((b, idx) => new OrgMenuButton(Guid.CreateVersion7(), b.Name, b.Code, idx + 1, true, true, ""))
                    .ToList();
                doc.Menus.Add(new(
                    spec.Id, null, "app", "k3s_observability", "节点与可观测中心", "Web",
                    spec.Name, spec.Code, spec.Icon, "#0EA5E9", 2,
                    spec.Code.Replace('.', '/'), "views/" + spec.Code.Replace('.', '/'), "_self", null,
                    spec.Order, true, false, true, spec.Desc, buttons, [], [], []));
            }
            else
            {
                for (var i = 0; i < spec.Buttons.Length; i++)
                {
                    var (bCode, bName) = spec.Buttons[i];
                    if (existing.Buttons.All(b => !string.Equals(b.Code, bCode, StringComparison.OrdinalIgnoreCase)))
                    {
                        existing.Buttons.Add(new(Guid.CreateVersion7(), bName, bCode, i + 1, true, true, ""));
                    }
                }
            }
        }
    }

    private static void EnsureStandardApplications(OrgRbacDocument doc)
    {
        void UpsertBuiltin(OrgApplication seed)
        {
            var idx = doc.Applications.FindIndex(a => string.Equals(a.Code, seed.Code, StringComparison.OrdinalIgnoreCase));
            if (idx < 0)
            {
                doc.Applications.Add(seed);
            }
            else
            {
                var cur = doc.Applications[idx];
                var lockedEnabled = seed.Code is "mainSystem" or "dsh_client" ? true : cur.Enabled;
                var upgradedEntryUrl = string.Equals(seed.Code, "ota_market", StringComparison.OrdinalIgnoreCase) &&
                    (string.IsNullOrWhiteSpace(cur.EntryUrl) || string.Equals(cur.EntryUrl.TrimEnd('/'), "https://ota.deepsingularity.cn", StringComparison.OrdinalIgnoreCase))
                    ? seed.EntryUrl
                    : (string.IsNullOrWhiteSpace(cur.EntryUrl) ? seed.EntryUrl : cur.EntryUrl);
                var upgradedDelivery = seed.DeliveryMode is "builtin_plugin"
                    ? "builtin_plugin"
                    : (string.IsNullOrWhiteSpace(cur.DeliveryMode) ? seed.DeliveryMode : cur.DeliveryMode);
                var upgradedOpenMode = cur.OpenMode is "embed_menu" or "new_tab"
                    ? cur.OpenMode
                    : (seed.OpenMode ?? "embed_menu");
                doc.Applications[idx] = cur with
                {
                    Code = seed.Code,
                    Kind = seed.Kind,
                    IsBuiltin = true,
                    OperatorControlled = seed.OperatorControlled,
                    AccessPolicy = seed.AccessPolicy,
                    Enabled = lockedEnabled,
                    EntryUrl = upgradedEntryUrl,
                    OidcClientId = string.IsNullOrWhiteSpace(cur.OidcClientId) ? seed.OidcClientId : cur.OidcClientId,
                    Icon = string.IsNullOrWhiteSpace(cur.Icon) ? seed.Icon : cur.Icon,
                    Tags = cur.Tags ?? seed.Tags,
                    DeliveryMode = upgradedDelivery,
                    OpenMode = upgradedOpenMode
                };
            }
        }

        UpsertBuiltin(new(
            "mainSystem", "平台管理后台", "console", "bi:shield-lock-fill",
            "jiangxin-gateway", "/admin/", "admin_only", true, true, true, 1,
            "企业组织架构、多应用权限矩阵、智能体连接器与全局安全策略管理后台（仅限管理员访问）。",
            ["综合协同"], false, "builtin_plugin", "embed_menu", null));
        UpsertBuiltin(new(
            "dsh_client", "DSH 客户端", "client", "bi:terminal-fill",
            "jiangxin-desktop", null, "all_members_default", true, true, true, 2,
            "面向企业全员默认开放的智能体工作台与桌面协同客户端。",
            ["综合协同", "制造业"], false, "external_sso", "new_tab", null));
        UpsertBuiltin(new(
            "ota_market", "OTA 软件市场", "official", "bi:cloud-arrow-up-fill",
            "ota-market", "/admin/?app=ota_market&section=ota-overview", "role_granted", false, true, true, 3,
            "官方应用版本分发、渠道灰度、离线包与终端设备远程运维中心（一键安装后可直接作为系统菜单或新页面专属工作区使用）。",
            ["设备运维", "制造业"], false, "builtin_plugin", "embed_menu", null));
        UpsertBuiltin(new(
            "k3s_observability", "节点与可观测中心", "official", "bi:hdd-network-fill",
            "k3s-observability", "/admin/?app=k3s_observability&section=obs-overview", "role_granted", true, true, true, 4,
            "K3s 集群节点与单机服务器运行状态监控、Cordon 调度管控及 ELK、Prometheus、Grafana、OTel 全链路与 Aspire 多版本可观测中心。",
            ["设备运维", "综合协同"], false, "builtin_plugin", "embed_menu", null));

        var order = 10;
        foreach (var grp in doc.Menus.Where(m => m.SystemScope == "app").GroupBy(m => m.AppCode, StringComparer.OrdinalIgnoreCase))
        {
            if (doc.Applications.Any(a => string.Equals(a.Code, grp.Key, StringComparison.OrdinalIgnoreCase))) continue;
            var first = grp.First();
            var kind = string.Equals(grp.Key, "prod_collab", StringComparison.OrdinalIgnoreCase) ? "lowcode" : "external";
            doc.Applications.Add(new(
                grp.Key,
                string.IsNullOrWhiteSpace(first.AppName) ? grp.Key : first.AppName,
                kind,
                "bi:boxes",
                null,
                null,
                "role_granted",
                true,
                false,
                false,
                order++,
                kind == "lowcode" ? "智搭业务应用菜单与数据权限配置" : "外部独立业务应用",
                kind == "lowcode" ? ["制造业"] : [],
                false,
                "external_sso",
                "new_tab",
                null));
        }
    }

    internal static string EffectiveDeliveryMode(OrgApplication app) =>
        app.DeliveryMode is "builtin_plugin" or "remote_plugin" or "external_sso"
            ? app.DeliveryMode
            : (string.Equals(app.Code, "ota_market", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(app.Code, "k3s_observability", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(app.Code, "mainSystem", StringComparison.OrdinalIgnoreCase)
                ? "builtin_plugin"
                : "external_sso");

    internal static string EffectiveOpenMode(OrgApplication app) =>
        app.OpenMode is "embed_menu" or "new_tab"
            ? app.OpenMode
            : (EffectiveDeliveryMode(app) == "external_sso" ? "new_tab" : "embed_menu");

    private static object ToApplicationView(OrgRbacDocument doc, OrgApplication app)
    {
        var appMenus = doc.Menus.Where(m => string.Equals(m.AppCode, app.Code, StringComparison.OrdinalIgnoreCase)).ToArray();
        var pageCount = appMenus.Count(m => m.Type != 1);
        var buttonCount = appMenus.Sum(m => m.Buttons.Count);
        var deliveryMode = EffectiveDeliveryMode(app);
        var openMode = EffectiveOpenMode(app);
        return new
        {
            code = app.Code,
            name = app.Name,
            kind = app.Kind,
            icon = app.Icon,
            oidcClientId = app.OidcClientId,
            entryUrl = app.EntryUrl,
            accessPolicy = app.AccessPolicy,
            enabled = app.Enabled,
            isBuiltin = app.IsBuiltin,
            operatorControlled = app.OperatorControlled,
            sortOrder = app.SortOrder,
            description = app.Description,
            tags = app.Tags ?? [],
            pinned = app.Pinned,
            deliveryMode,
            openMode,
            remoteEntry = app.RemoteEntry,
            systemScope = string.Equals(app.Code, "mainSystem", StringComparison.OrdinalIgnoreCase) ? "system" : "app",
            menuCount = pageCount,
            totalNodeCount = appMenus.Length,
            buttonCount
        };
    }

    internal Task<object> AppsAsync(Guid tenant, CancellationToken ct) =>
        ReadAsync<object>(tenant, async db =>
        {
            var doc = ParseRbac(await db.Set<OrgRbacConfigRow>().FindAsync([tenant.ToString("D")], ct).ConfigureAwait(false));
            return new
            {
                items = doc.Applications
                    .OrderByDescending(a => a.Pinned)
                    .ThenBy(a => a.SortOrder)
                    .ThenBy(a => a.Code, StringComparer.Ordinal)
                    .Select(a => ToApplicationView(doc, a))
                    .ToArray()
            };
        }, ct);

    internal Task<bool> IsAllowedSsoTargetUrlAsync(Uri targetUri, Guid? sessionTenantId, CancellationToken ct)
    {
        var authority = targetUri.GetLeftPart(UriPartial.Authority);
        static bool MatchesAny(IEnumerable<OrgApplication> apps, string auth) =>
            apps.Any(a => !string.IsNullOrWhiteSpace(a.EntryUrl) &&
                Uri.TryCreate(a.EntryUrl, UriKind.Absolute, out var entry) &&
                string.Equals(entry.GetLeftPart(UriPartial.Authority), auth, StringComparison.OrdinalIgnoreCase));

        if (MatchesAny(DefaultRbac().Applications, authority))
            return Task.FromResult(true);

        return ReadAsync(null, async db =>
        {
            if (sessionTenantId is { } tid)
            {
                var doc = ParseRbac(await db.Set<OrgRbacConfigRow>().FindAsync([tid.ToString("D")], ct).ConfigureAwait(false));
                if (MatchesAny(doc.Applications, authority)) return true;
            }
            var rows = await db.Set<OrgRbacConfigRow>().AsNoTracking().ToArrayAsync(ct).ConfigureAwait(false);
            return rows.Any(r => MatchesAny(ParseRbac(r).Applications, authority));
        }, ct);
    }

    internal Task<object> SaveAppAsync(Guid tenant, string actor, bool isPlatformOperator, string? routeCode, OrgApplicationInput input, CancellationToken ct) =>
        EditRbacAsync<object>(tenant, actor, routeCode is null ? "app.created" : "app.updated", (_, doc) =>
        {
            var old = string.IsNullOrWhiteSpace(routeCode)
                ? null
                : doc.Applications.SingleOrDefault(a => string.Equals(a.Code, routeCode.Trim(), StringComparison.OrdinalIgnoreCase)) ?? throw Missing();

            var code = old is not null ? old.Code : FlexibleCode(input.Code, "app");
            if (old is null && doc.Applications.Any(a => string.Equals(a.Code, code, StringComparison.OrdinalIgnoreCase)))
                throw Conflict();

            var name = Required(input.Name ?? old?.Name, 50);
            if (doc.Applications.Any(a => !string.Equals(a.Code, code, StringComparison.OrdinalIgnoreCase) && string.Equals(a.Name, name, StringComparison.OrdinalIgnoreCase)))
                throw Conflict();

            if (old is { OperatorControlled: true } && !isPlatformOperator)
            {
                if (input.Enabled is { } reqEnabled && reqEnabled != old.Enabled ||
                    input.OidcClientId is not null && !string.Equals(input.OidcClientId.Trim(), old.OidcClientId ?? "", StringComparison.Ordinal) ||
                    input.EntryUrl is not null && !string.Equals(input.EntryUrl.Trim(), old.EntryUrl ?? "", StringComparison.Ordinal))
                {
                    throw IdentityAccountContext.Error(PlatformErrors.AuthzDenied);
                }
            }

            var kind = old is { IsBuiltin: true }
                ? old.Kind
                : (input.Kind ?? old?.Kind ?? "external").Trim().ToLowerInvariant();
            if (old is null && kind is not ("external" or "lowcode")) throw Invalid();
            if (kind is not ("console" or "client" or "official" or "external" or "lowcode")) throw Invalid();

            var accessPolicy = old is { IsBuiltin: true }
                ? old.AccessPolicy
                : (input.AccessPolicy ?? old?.AccessPolicy ?? "role_granted").Trim().ToLowerInvariant();
            if (accessPolicy is not ("admin_only" or "all_members_default" or "role_granted")) throw Invalid();

            string? entryUrl = input.EntryUrl is null ? old?.EntryUrl : OptionalText(input.EntryUrl, 500);
            if (string.IsNullOrWhiteSpace(entryUrl)) entryUrl = null;
            if (entryUrl is not null &&
                !entryUrl.StartsWith('/') &&
                !entryUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                !entryUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                throw Invalid();
            }

            string? oidcClientId = old is { Code: "mainSystem" or "dsh_client" }
                ? old.OidcClientId
                : (input.OidcClientId is null ? old?.OidcClientId : OptionalText(input.OidcClientId, 64));
            if (string.IsNullOrWhiteSpace(oidcClientId)) oidcClientId = null;

            var enabled = old is { Code: "mainSystem" or "dsh_client" }
                ? true
                : (input.Enabled ?? old?.Enabled ?? true);

            var tags = input.Tags is null
                ? (old?.Tags ?? [])
                : input.Tags
                    .Where(t => !string.IsNullOrWhiteSpace(t))
                    .Select(t => OptionalText(t, 24))
                    .Where(t => !string.IsNullOrWhiteSpace(t))
                    .Select(t => t!)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Take(8)
                    .ToArray();
            var pinned = input.Pinned ?? old?.Pinned ?? false;

            var deliveryMode = old is { IsBuiltin: true }
                ? EffectiveDeliveryMode(old)
                : (input.DeliveryMode ?? (old is null ? "external_sso" : EffectiveDeliveryMode(old))).Trim().ToLowerInvariant();
            if (old is null && deliveryMode is "builtin_plugin") throw Invalid();
            if (deliveryMode is not ("builtin_plugin" or "remote_plugin" or "external_sso")) throw Invalid();

            var defaultOpenMode = deliveryMode == "external_sso" ? "new_tab" : "embed_menu";
            var openMode = (input.OpenMode ?? (old is null ? defaultOpenMode : EffectiveOpenMode(old))).Trim().ToLowerInvariant();
            if (openMode is not ("embed_menu" or "new_tab")) throw Invalid();
            if (deliveryMode == "external_sso" && string.IsNullOrWhiteSpace(entryUrl)) openMode = "new_tab";

            string? remoteEntry = input.RemoteEntry is null ? old?.RemoteEntry : OptionalText(input.RemoteEntry, 300);
            if (string.IsNullOrWhiteSpace(remoteEntry)) remoteEntry = null;
            if (remoteEntry is not null && !remoteEntry.StartsWith("/remotes/", StringComparison.Ordinal))
                throw Invalid();
            if (deliveryMode == "remote_plugin" && string.IsNullOrWhiteSpace(remoteEntry))
                remoteEntry = $"/remotes/{code}/client.js";

            if (deliveryMode is "builtin_plugin" or "remote_plugin" && string.IsNullOrWhiteSpace(entryUrl))
                entryUrl = $"/admin/?app={Uri.EscapeDataString(code)}";

            var saved = new OrgApplication(
                code,
                name,
                kind,
                OptionalText(input.Icon, 80) ?? old?.Icon ?? (kind == "lowcode" ? "bi:grid-1x2-fill" : "bi:box-arrow-up-right"),
                oidcClientId,
                entryUrl,
                accessPolicy,
                enabled,
                old?.IsBuiltin ?? false,
                old?.OperatorControlled ?? false,
                Math.Clamp(input.SortOrder ?? old?.SortOrder ?? 20, 0, 999999),
                input.Description is null ? (old?.Description ?? "") : (OptionalText(input.Description, 500) ?? ""),
                tags,
                pinned,
                deliveryMode,
                openMode,
                remoteEntry);

            if (old is null) doc.Applications.Add(saved);
            else doc.Applications[doc.Applications.IndexOf(old)] = saved;

            if (string.Equals(saved.Code, "ota_market", StringComparison.OrdinalIgnoreCase))
                EnsureOtaMarketMenus(doc);
            if (string.Equals(saved.Code, "k3s_observability", StringComparison.OrdinalIgnoreCase))
                EnsureClusterObservabilityMenus(doc);

            for (var i = 0; i < doc.Menus.Count; i++)
            {
                if (string.Equals(doc.Menus[i].AppCode, saved.Code, StringComparison.OrdinalIgnoreCase) &&
                    doc.Menus[i].AppName != saved.Name)
                {
                    doc.Menus[i] = doc.Menus[i] with { AppName = saved.Name };
                }
            }

            return Task.FromResult(ToApplicationView(doc, saved));
        }, ct);

    internal Task<bool> DeleteAppAsync(Guid tenant, string actor, bool isPlatformOperator, string routeCode, CancellationToken ct) =>
        EditRbacAsync(tenant, actor, "app.deleted", (_, doc) =>
        {
            var app = doc.Applications.SingleOrDefault(a => string.Equals(a.Code, routeCode.Trim(), StringComparison.OrdinalIgnoreCase)) ?? throw Missing();
            if (app.IsBuiltin || (app.OperatorControlled && !isPlatformOperator)) throw Invalid();
            if (doc.Menus.Any(m => string.Equals(m.AppCode, app.Code, StringComparison.OrdinalIgnoreCase)))
                throw Conflict();

            foreach (var key in doc.Grants.Keys.ToArray())
            {
                var g = doc.Grants[key];
                if (g.AppCodes is { Length: > 0 })
                {
                    doc.Grants[key] = g with
                    {
                        AppCodes = g.AppCodes.Where(c => !string.Equals(c, app.Code, StringComparison.OrdinalIgnoreCase)).ToArray()
                    };
                }
            }
            return Task.FromResult(doc.Applications.Remove(app));
        }, ct);

    internal Task<object> MenusAsync(Guid tenant, string? systemScope, string? appCode, string? category, string? enabled, string? q, CancellationToken ct) =>
        ReadAsync<object>(tenant, async db =>
        {
            var doc = ParseRbac(await db.Set<OrgRbacConfigRow>().FindAsync([tenant.ToString("D")], ct).ConfigureAwait(false));
            IEnumerable<OrgMenuItem> pool = doc.Menus;

            if (!string.IsNullOrWhiteSpace(systemScope) && systemScope != "all")
                pool = pool.Where(m => string.Equals(m.SystemScope, systemScope, StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrWhiteSpace(appCode))
                pool = pool.Where(m => string.Equals(m.AppCode, appCode, StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrWhiteSpace(category))
                pool = pool.Where(m => string.Equals(m.Category, category, StringComparison.OrdinalIgnoreCase));

            var scopedList = pool.OrderBy(m => m.SortOrder).ThenBy(m => m.Name).ToArray();
            var byId = doc.Menus.ToDictionary(m => m.Id, StringComparer.Ordinal);

            bool? enabledFilter = enabled switch
            {
                "true" or "1" or "active" => true,
                "false" or "0" or "disabled" => false,
                _ => null
            };
            var kw = q?.Trim();

            var appsSummary = doc.Applications
                .OrderBy(a => a.SortOrder)
                .ThenBy(a => a.Code, StringComparer.Ordinal)
                .Select(a => new
                {
                    appCode = a.Code,
                    appName = a.Name,
                    kind = a.Kind,
                    enabled = a.Enabled,
                    systemScope = string.Equals(a.Code, "mainSystem", StringComparison.OrdinalIgnoreCase) ? "system" : "app"
                })
                .ToArray();

            if (enabledFilter is null && string.IsNullOrEmpty(kw))
            {
                return new { items = scopedList, apps = appsSummary };
            }

            // 树形过滤：命中节点自动保留其上级目录链，保证树结构不断链
            var keepIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in scopedList)
            {
                if (enabledFilter is { } ef && item.Enabled != ef) continue;
                if (!string.IsNullOrEmpty(kw) &&
                    !item.Name.Contains(kw, StringComparison.OrdinalIgnoreCase) &&
                    !item.Code.Contains(kw, StringComparison.OrdinalIgnoreCase) &&
                    !item.UrlAddress.Contains(kw, StringComparison.OrdinalIgnoreCase))
                    continue;

                keepIds.Add(item.Id);
                var p = item.ParentId;
                var guard = 0;
                while (!string.IsNullOrEmpty(p) && byId.TryGetValue(p, out var parent) && guard++ < 16)
                {
                    keepIds.Add(parent.Id);
                    p = parent.ParentId;
                }
            }

            return new
            {
                items = scopedList.Where(m => keepIds.Contains(m.Id)).ToArray(),
                apps = appsSummary
            };
        }, ct);

    internal Task<OrgMenuItem> SaveMenuAsync(Guid tenant, string actor, string? id, OrgMenuInput input, CancellationToken ct) =>
        EditRbacAsync(tenant, actor, id is null ? "menu.created" : "menu.updated", (_, doc) =>
        {
            var old = string.IsNullOrWhiteSpace(id) ? null : doc.Menus.SingleOrDefault(m => m.Id == id) ?? throw Missing();
            var scope = (input.SystemScope ?? old?.SystemScope ?? "system").ToLowerInvariant();
            if (scope is not ("system" or "app")) throw Invalid();
            var category = scope == "system" ? "Web" : (input.Category ?? old?.Category ?? "Web");
            if (category is not ("Web" or "App")) throw Invalid();

            var appCode = scope == "system" ? "mainSystem" : Code(input.AppCode ?? old?.AppCode ?? "dsh_client");
            var registeredApp = doc.Applications.FirstOrDefault(a => string.Equals(a.Code, appCode, StringComparison.OrdinalIgnoreCase));
            var appName = scope == "system"
                ? "平台管理后台"
                : Required(input.AppName ?? registeredApp?.Name ?? old?.AppName ?? "业务应用", 50);
            if (scope == "app" && registeredApp is null)
            {
                doc.Applications.Add(new(appCode, appName, "external", "bi:boxes", null, null, "role_granted", true, false, false, 30, ""));
            }
            var parentId = string.IsNullOrWhiteSpace(input.ParentId) || input.ParentId == "-1" ? null : input.ParentId.Trim();

            if (parentId is not null)
            {
                if (old is not null && parentId == old.Id) throw Invalid();
                var parent = doc.Menus.SingleOrDefault(m => m.Id == parentId) ?? throw Invalid();
                if (parent.Type != 1 || parent.Category != category || parent.AppCode != appCode) throw Invalid();
            }

            var type = input.Type;
            if (scope == "system" && type is not (1 or 2 or 7)) throw Invalid();
            if (scope == "app" && category == "Web" && type is not (1 or 2 or 3 or 4 or 5 or 6 or 7 or 8 or 9 or 10 or 11)) throw Invalid();
            if (category == "App")
            {
                if (parentId is null && type != 1) throw Invalid();
                if (type is not (1 or 2 or 3 or 5 or 7 or 8 or 9 or 10 or 11)) throw Invalid();
            }

            if (old is not null && old.Type == 1 && type != 1 && doc.Menus.Any(m => m.ParentId == old.Id))
                throw Conflict();

            var name = Required(input.Name, 50);
            var code = Code(input.Code);
            if (doc.Menus.Any(m => m.Id != old?.Id && m.AppCode == appCode && m.Category == category && m.ParentId == parentId && m.Name == name))
                throw Conflict();
            if (doc.Menus.Any(m => m.Id != old?.Id && m.AppCode == appCode && m.Category == category && string.Equals(m.Code, code, StringComparison.OrdinalIgnoreCase)))
                throw Conflict();

            var linkTarget = input.LinkTarget is "_blank" ? "_blank" : "_self";
            var pageAddress = OptionalText(input.PageAddress, 300) ?? "";
            var moduleRef = OptionalText(input.ModuleRef, 120);
            var urlAddress = OptionalText(input.UrlAddress, 300) ?? "";

            if (type == 7 && (string.IsNullOrWhiteSpace(pageAddress) ||
                (!pageAddress.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && !pageAddress.StartsWith("https://", StringComparison.OrdinalIgnoreCase))))
                throw Invalid();

            if (category == "App")
            {
                urlAddress = type == 1 ? "" : (string.IsNullOrEmpty(pageAddress) ? $"pages/apply/{code}" : pageAddress);
            }
            else if (type != 1 && !(type == 7 && linkTarget == "_blank") && type != 6)
            {
                urlAddress = string.IsNullOrWhiteSpace(urlAddress) ? code.Replace('.', '/') : urlAddress.TrimStart('/');
                if (doc.Menus.Any(m => m.Id != old?.Id && m.AppCode == appCode && m.Category == category && m.Type != 1 &&
                    !string.IsNullOrEmpty(m.UrlAddress) && string.Equals(m.UrlAddress, urlAddress, StringComparison.OrdinalIgnoreCase)))
                    throw Conflict();
            }

            if (string.IsNullOrEmpty(pageAddress) && type != 1)
            {
                pageAddress = type switch
                {
                    2 => "views/" + urlAddress,
                    3 or 11 => "model/" + code,
                    4 => "dictionary/" + code,
                    5 or 10 => "report/" + code,
                    6 => "screen/" + code,
                    8 => "portal/" + code,
                    9 => "flow/" + code,
                    _ => urlAddress
                };
            }

            var buttons = old?.Buttons ?? [];
            if (old is null && type == 4 && buttons.Count == 0)
            {
                buttons =
                [
                    new(Guid.CreateVersion7(), "新增", "btn_add", 1, true, false, "新增字典项"),
                    new(Guid.CreateVersion7(), "编辑", "btn_edit", 2, true, false, "编辑字典项"),
                    new(Guid.CreateVersion7(), "删除", "btn_remove", 3, true, false, "删除字典项")
                ];
            }

            var item = new OrgMenuItem(
                old?.Id ?? ("menu-" + Guid.CreateVersion7().ToString("N")[..12]),
                parentId,
                scope,
                appCode,
                appName,
                category,
                name,
                code,
                OptionalText(input.Icon, 60) ?? (type == 1 ? "Folder" : "FileText"),
                OptionalText(input.IconColor, 20) ?? "#1664FF",
                type,
                urlAddress,
                pageAddress,
                linkTarget,
                moduleRef,
                Math.Clamp(input.SortOrder ?? old?.SortOrder ?? 0, 0, 999999),
                input.Enabled ?? old?.Enabled ?? true,
                input.Hidden ?? old?.Hidden ?? false,
                old?.IsMain ?? false,
                OptionalText(input.Description, 500) ?? "",
                buttons,
                old?.Columns ?? [],
                old?.Forms ?? [],
                old?.DataSchemes ?? []);

            if (old is null) doc.Menus.Add(item);
            else doc.Menus[doc.Menus.IndexOf(old)] = item;
            return Task.FromResult(item);
        }, ct);

    internal Task<bool> DeleteMenuAsync(Guid tenant, string actor, string menuId, CancellationToken ct) =>
        EditRbacAsync(tenant, actor, "menu.deleted", (_, doc) =>
        {
            var menu = doc.Menus.SingleOrDefault(m => m.Id == menuId) ?? throw Missing();
            if (menu.IsMain || doc.Menus.Any(m => m.ParentId == menuId)) throw Conflict();

            var btnIds = menu.Buttons.Select(b => b.Id.ToString("D")).ToHashSet(StringComparer.Ordinal);
            var colIds = menu.Columns.Select(c => c.Id.ToString("D")).ToHashSet(StringComparer.Ordinal);
            var formIds = menu.Forms.Select(f => f.Id.ToString("D")).ToHashSet(StringComparer.Ordinal);
            var schemeIds = menu.DataSchemes.Select(s => s.Id.ToString("D")).ToHashSet(StringComparer.Ordinal);

            foreach (var key in doc.Grants.Keys.ToArray())
            {
                var g = doc.Grants[key];
                doc.Grants[key] = new OrgGrantSet(
                    g.MenuIds.Where(x => x != menuId).ToArray(),
                    g.ButtonIds.Where(x => !btnIds.Contains(x)).ToArray(),
                    g.ColumnIds.Where(x => !colIds.Contains(x)).ToArray(),
                    g.FormIds.Where(x => !formIds.Contains(x)).ToArray(),
                    g.DataSchemeIds.Where(x => !schemeIds.Contains(x)).ToArray(),
                    g.AgentServiceIds,
                    g.AppCodes);
            }

            return Task.FromResult(doc.Menus.Remove(menu));
        }, ct);

    internal Task<MenuTemplateBundle> ExportMenuTemplateAsync(Guid tenant, string menuId, CancellationToken ct) =>
        ReadAsync(tenant, async db =>
        {
            var doc = ParseRbac(await db.Set<OrgRbacConfigRow>().FindAsync([tenant.ToString("D")], ct).ConfigureAwait(false));
            var menu = doc.Menus.SingleOrDefault(m => m.Id == menuId) ?? throw Missing();
            if (menu.Type == 1) throw Invalid();
            return new MenuTemplateBundle("1.0", menu);
        }, ct);

    internal Task<OrgMenuItem> ImportMenuTemplateAsync(Guid tenant, string actor, MenuTemplateImportInput input, CancellationToken ct) =>
        EditRbacAsync(tenant, actor, "menu.imported", (_, doc) =>
        {
            var tpl = input.Template ?? throw Invalid();
            var scope = (input.SystemScope ?? tpl.SystemScope ?? "system").ToLowerInvariant();
            var category = scope == "system" ? "Web" : (input.Category ?? tpl.Category ?? "Web");
            var appCode = scope == "system" ? "mainSystem" : Code(input.AppCode ?? (tpl.AppCode == "mainSystem" ? "prod_collab" : tpl.AppCode));
            var appName = scope == "system" ? "平台管理端" : Required(input.AppName ?? tpl.AppName ?? "业务应用", 50);
            var parentId = string.IsNullOrWhiteSpace(input.ParentId) || input.ParentId == "-1" ? null : input.ParentId.Trim();

            if (category == "App" && parentId is null && tpl.Type != 1) throw Invalid();
            if (parentId is not null)
            {
                var parent = doc.Menus.SingleOrDefault(m => m.Id == parentId) ?? throw Invalid();
                if (parent.Type != 1 || parent.Category != category || parent.AppCode != appCode) throw Invalid();
            }

            var append = string.Equals(input.ConflictMode, "append", StringComparison.OrdinalIgnoreCase);
            var name = Required(tpl.Name, 50);
            var code = Code(tpl.Code);
            var url = tpl.UrlAddress ?? "";

            var hasConflict = doc.Menus.Any(m =>
                (m.AppCode == appCode && m.Category == category && m.ParentId == parentId && m.Name == name) ||
                (m.Category == category && string.Equals(m.Code, code, StringComparison.OrdinalIgnoreCase)) ||
                (!string.IsNullOrEmpty(url) && m.AppCode == appCode && m.Category == category && string.Equals(m.UrlAddress, url, StringComparison.OrdinalIgnoreCase)));

            if (hasConflict)
            {
                if (!append) throw Conflict();
                var suffix = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(3))[..5];
                name = (name.Length > 40 ? name[..40] : name) + ".副本" + suffix;
                code = (code.Length > 54 ? code[..54] : code) + "." + suffix;
                if (!string.IsNullOrEmpty(url)) url = url.TrimEnd('/') + "-" + suffix;
            }

            var imported = new OrgMenuItem(
                "menu-" + Guid.CreateVersion7().ToString("N")[..12],
                parentId,
                scope,
                appCode,
                appName,
                category,
                name,
                code,
                string.IsNullOrWhiteSpace(tpl.Icon) ? "FileText" : tpl.Icon,
                string.IsNullOrWhiteSpace(tpl.IconColor) ? "#1664FF" : tpl.IconColor,
                tpl.Type,
                url,
                tpl.PageAddress ?? "",
                tpl.LinkTarget == "_blank" ? "_blank" : "_self",
                tpl.ModuleRef,
                tpl.SortOrder,
                tpl.Enabled,
                tpl.Hidden,
                false,
                tpl.Description ?? "",
                (tpl.Buttons ?? []).Select(b => b with { Id = Guid.CreateVersion7(), IsMain = false }).ToList(),
                (tpl.Columns ?? []).Select(c => c with { Id = Guid.CreateVersion7(), IsMain = false }).ToList(),
                (tpl.Forms ?? []).Select(f => f with { Id = Guid.CreateVersion7(), IsMain = false }).ToList(),
                (tpl.DataSchemes ?? []).Select(s => s with { Id = Guid.CreateVersion7(), IsMain = s.AllData }).ToList());

            doc.Menus.Add(imported);
            return Task.FromResult(imported);
        }, ct);

    // ─────────────── 8B：菜单四类子级权限资源管理 ───────────────

    internal Task<OrgMenuButton> SaveMenuButtonAsync(Guid tenant, string actor, string menuId, Guid? buttonId, OrgMenuButtonInput input, CancellationToken ct) =>
        EditRbacAsync(tenant, actor, buttonId is null ? "menu_button.created" : "menu_button.updated", (_, doc) =>
        {
            var menu = doc.Menus.SingleOrDefault(m => m.Id == menuId) ?? throw Missing();
            var old = buttonId is null ? null : menu.Buttons.SingleOrDefault(b => b.Id == buttonId) ?? throw Missing();
            var name = Required(input.Name, 50);
            var code = Code(input.Code);
            if (menu.Buttons.Any(b => b.Id != buttonId && (b.Name == name || string.Equals(b.Code, code, StringComparison.OrdinalIgnoreCase))))
                throw Conflict();

            var item = new OrgMenuButton(
                old?.Id ?? Guid.CreateVersion7(),
                name,
                code,
                Math.Clamp(input.SortOrder ?? old?.SortOrder ?? 0, 0, 999999),
                input.Enabled ?? old?.Enabled ?? true,
                old?.IsMain ?? false,
                OptionalText(input.Description, 300) ?? "");

            if (old is null) menu.Buttons.Add(item);
            else menu.Buttons[menu.Buttons.IndexOf(old)] = item;
            return Task.FromResult(item);
        }, ct);

    internal Task<object> ImportMenuButtonsFromActionsAsync(Guid tenant, string actor, string menuId, MenuImportActionsInput input, CancellationToken ct) =>
        EditRbacAsync<object>(tenant, actor, "menu_button.imported_actions", (_, doc) =>
        {
            var menu = doc.Menus.SingleOrDefault(m => m.Id == menuId) ?? throw Missing();
            var ids = (input.ActionIds ?? []).Distinct().ToArray();
            if (ids.Length == 0) throw Invalid();

            var selected = doc.Actions.Where(a => ids.Contains(a.Id)).ToArray();
            if (selected.Length != ids.Length) throw Invalid();
            if (selected.Any(a => menu.Buttons.Any(b => b.Name == a.Name || string.Equals(b.Code, a.Code, StringComparison.OrdinalIgnoreCase))))
                throw Conflict();

            var added = new List<OrgMenuButton>(selected.Length);
            foreach (var act in selected)
            {
                var btn = new OrgMenuButton(Guid.CreateVersion7(), act.Name, act.Code, act.SortOrder, true, false, act.Description);
                menu.Buttons.Add(btn);
                added.Add(btn);
            }
            return Task.FromResult<object>(new { items = added });
        }, ct);

    internal Task<bool> DeleteMenuButtonAsync(Guid tenant, string actor, string menuId, Guid buttonId, CancellationToken ct) =>
        EditRbacAsync(tenant, actor, "menu_button.deleted", (_, doc) =>
        {
            var menu = doc.Menus.SingleOrDefault(m => m.Id == menuId) ?? throw Missing();
            var old = menu.Buttons.SingleOrDefault(b => b.Id == buttonId) ?? throw Missing();
            if (old.IsMain) throw Conflict();
            var idStr = buttonId.ToString("D");
            foreach (var k in doc.Grants.Keys.ToArray())
                doc.Grants[k] = doc.Grants[k] with { ButtonIds = doc.Grants[k].ButtonIds.Where(x => x != idStr).ToArray() };
            return Task.FromResult(menu.Buttons.Remove(old));
        }, ct);

    internal Task<OrgMenuField> SaveMenuFieldAsync(Guid tenant, string actor, string menuId, string kind, Guid? fieldId, OrgMenuFieldInput input, CancellationToken ct) =>
        EditRbacAsync(tenant, actor, $"menu_{kind}.saved", (_, doc) =>
        {
            var menu = doc.Menus.SingleOrDefault(m => m.Id == menuId) ?? throw Missing();
            var targetList = kind == "form" ? menu.Forms : kind == "column" ? menu.Columns : throw Invalid();
            var old = fieldId is null ? null : targetList.SingleOrDefault(f => f.Id == fieldId) ?? throw Missing();
            var built = BuildMenuField(targetList, fieldId, old, input);
            if (old is null) targetList.Add(built);
            else targetList[targetList.IndexOf(old)] = built;
            return Task.FromResult(built);
        }, ct);

    internal Task<object> BatchSaveMenuFieldsAsync(Guid tenant, string actor, string menuId, string kind, MenuBatchFieldsInput input, CancellationToken ct) =>
        EditRbacAsync<object>(tenant, actor, $"menu_{kind}.batch_saved", (_, doc) =>
        {
            var menu = doc.Menus.SingleOrDefault(m => m.Id == menuId) ?? throw Missing();
            var targetList = kind == "form" ? menu.Forms : kind == "column" ? menu.Columns : throw Invalid();
            var items = input.Items ?? [];
            if (items.Length is 0 or > 200) throw Invalid();
            var added = new List<OrgMenuField>(items.Length);
            foreach (var raw in items)
            {
                var built = BuildMenuField(targetList, null, null, raw);
                targetList.Add(built);
                added.Add(built);
            }
            return Task.FromResult<object>(new { items = added });
        }, ct);

    private static OrgMenuField BuildMenuField(List<OrgMenuField> existingList, Guid? fieldId, OrgMenuField? old, OrgMenuFieldInput input)
    {
        var name = Required(input.Name, 50);
        var code = Code(input.Code);
        var rule = input.FieldRule ?? old?.FieldRule ?? 0;
        if (rule is not (0 or 1 or 2)) throw Invalid();
        var childKey = rule == 2 ? Required(input.ChildTableKey, 50) : null;
        var bindTable = OptionalText(input.BindTable, 80) ?? old?.BindTable ?? "";

        if (existingList.Any(f => f.Id != fieldId && f.FieldRule == rule && f.ChildTableKey == childKey &&
            string.Equals(f.Code, code, StringComparison.OrdinalIgnoreCase)))
            throw Conflict();

        var fieldType = (input.FieldType ?? old?.FieldType ?? "text").ToLowerInvariant();
        if (fieldType is not ("text" or "number" or "date" or "select" or "switch" or "organize" or "position" or "user"))
            fieldType = "text";

        return new OrgMenuField(
            old?.Id ?? Guid.CreateVersion7(),
            name,
            code,
            bindTable,
            rule,
            childKey,
            fieldType,
            Math.Clamp(input.SortOrder ?? old?.SortOrder ?? 0, 0, 999999),
            input.Enabled ?? old?.Enabled ?? true,
            old?.IsMain ?? false,
            OptionalText(input.Description, 300) ?? "");
    }

    internal Task<bool> DeleteMenuFieldAsync(Guid tenant, string actor, string menuId, string kind, Guid fieldId, CancellationToken ct) =>
        EditRbacAsync(tenant, actor, $"menu_{kind}.deleted", (_, doc) =>
        {
            var menu = doc.Menus.SingleOrDefault(m => m.Id == menuId) ?? throw Missing();
            var targetList = kind == "form" ? menu.Forms : kind == "column" ? menu.Columns : throw Invalid();
            var old = targetList.SingleOrDefault(f => f.Id == fieldId) ?? throw Missing();
            if (old.IsMain) throw Conflict();
            var idStr = fieldId.ToString("D");
            foreach (var k in doc.Grants.Keys.ToArray())
            {
                doc.Grants[k] = kind == "form"
                    ? doc.Grants[k] with { FormIds = doc.Grants[k].FormIds.Where(x => x != idStr).ToArray() }
                    : doc.Grants[k] with { ColumnIds = doc.Grants[k].ColumnIds.Where(x => x != idStr).ToArray() };
            }
            return Task.FromResult(targetList.Remove(old));
        }, ct);

    internal Task<OrgMenuDataScheme> CreatePresetAllDataSchemeAsync(Guid tenant, string actor, string menuId, CancellationToken ct) =>
        EditRbacAsync(tenant, actor, "menu_data_scheme.preset_all", (_, doc) =>
        {
            var menu = doc.Menus.SingleOrDefault(m => m.Id == menuId) ?? throw Missing();
            if (menu.DataSchemes.Any(s => s.AllData || string.Equals(s.Code, "all_data", StringComparison.OrdinalIgnoreCase)))
                throw Conflict();
            var scheme = new OrgMenuDataScheme(Guid.CreateVersion7(), "all_data", "全部数据", true, "and", [], "全部数据（不限制行级范围）", false);
            menu.DataSchemes.Insert(0, scheme);
            return Task.FromResult(scheme);
        }, ct);

    internal Task<OrgMenuDataScheme> SaveMenuDataSchemeAsync(Guid tenant, string actor, string menuId, Guid? schemeId, OrgMenuDataSchemeInput input, CancellationToken ct) =>
        EditRbacAsync(tenant, actor, schemeId is null ? "menu_data_scheme.created" : "menu_data_scheme.updated", (_, doc) =>
        {
            var menu = doc.Menus.SingleOrDefault(m => m.Id == menuId) ?? throw Missing();
            var old = schemeId is null ? null : menu.DataSchemes.SingleOrDefault(s => s.Id == schemeId) ?? throw Missing();
            if (old is { AllData: true }) throw Invalid();

            var code = Code(input.Code);
            var name = Required(input.Name, 50);
            if (menu.DataSchemes.Any(s => s.Id != schemeId && (s.Name == name || string.Equals(s.Code, code, StringComparison.OrdinalIgnoreCase))))
                throw Conflict();

            var matchLogic = input.MatchLogic == "or" ? "or" : "and";
            var groups = (input.Groups ?? [])
                .Where(g => g.Conditions is { Length: > 0 })
                .Select(g => new OrgDataConditionGroup(
                    g.Logic == "or" ? "or" : "and",
                    g.Conditions.Select(ValidateConditionRow).ToArray()))
                .ToArray();
            if (groups.Length == 0) throw Invalid();

            var scheme = new OrgMenuDataScheme(
                old?.Id ?? Guid.CreateVersion7(),
                code,
                name,
                false,
                matchLogic,
                groups,
                FormatConditionText(matchLogic, groups),
                old?.IsMain ?? false);

            if (old is null) menu.DataSchemes.Add(scheme);
            else menu.DataSchemes[menu.DataSchemes.IndexOf(old)] = scheme;
            return Task.FromResult(scheme);
        }, ct);

    private static OrgDataConditionRow ValidateConditionRow(OrgDataConditionRow row)
    {
        var field = Required(row.Field, 80);
        var fieldName = string.IsNullOrWhiteSpace(row.FieldName) ? field : row.FieldName.Trim();
        var symbol = Required(row.Symbol, 20);
        var valueType = row.ValueType == "systemVar" ? "systemVar" : "custom";
        var isNullOp = symbol is "null" or "notNull";
        var val = isNullOp ? "" : Required(row.Value, 200);
        return new OrgDataConditionRow(field, fieldName, string.IsNullOrWhiteSpace(row.FieldType) ? "text" : row.FieldType, symbol, valueType, val);
    }

    internal static string FormatConditionText(string matchLogic, IReadOnlyList<OrgDataConditionGroup> groups)
    {
        static string SymbolText(string sym) => sym switch
        {
            "==" => "等于",
            "<>" => "不等于",
            "like" => "包含",
            "notLike" => "不包含",
            ">" => "大于",
            ">=" => "大于等于",
            "<" => "小于",
            "<=" => "小于等于",
            "between" => "介于",
            "in" => "包含任意一个",
            "notIn" => "不包含任意一个",
            "null" => "为空",
            "notNull" => "不为空",
            _ => sym
        };

        static string ValueText(OrgDataConditionRow r)
        {
            if (r.Symbol is "null" or "notNull") return "";
            if (r.ValueType == "systemVar")
            {
                return r.Value switch
                {
                    "@currentTime" => "当前时间",
                    "@userId" => "当前用户",
                    "@userAndSub" => "当前用户及下属",
                    "@userAndProgeny" => "当前用户及子孙下属",
                    "@organizeId" => "当前用户所属组织",
                    "@organizeAndSub" => "当前用户所属组织及子组织",
                    "@organizeAndProgeny" => "当前用户所属组织及子孙组织",
                    "@positionId" => "当前用户所属岗位",
                    "@positionAndSub" => "当前用户所属岗位及子岗位",
                    "@positionAndProgeny" => "当前用户所属岗位及子孙岗位",
                    _ => r.Value ?? ""
                };
            }
            return r.Value ?? "";
        }

        var groupTexts = groups.Select(g =>
        {
            var joiner = g.Logic == "or" ? " 或 " : " 且 ";
            var parts = g.Conditions.Select(c =>
            {
                var vt = ValueText(c);
                return string.IsNullOrEmpty(vt)
                    ? $"{c.FieldName} {SymbolText(c.Symbol)}"
                    : $"{c.FieldName} {SymbolText(c.Symbol)} {vt}";
            });
            return "(" + string.Join(joiner, parts) + ")";
        });

        return string.Join(matchLogic == "or" ? " 或 " : " 且 ", groupTexts);
    }

    internal Task<bool> DeleteMenuDataSchemeAsync(Guid tenant, string actor, string menuId, Guid schemeId, CancellationToken ct) =>
        EditRbacAsync(tenant, actor, "menu_data_scheme.deleted", (_, doc) =>
        {
            var menu = doc.Menus.SingleOrDefault(m => m.Id == menuId) ?? throw Missing();
            var old = menu.DataSchemes.SingleOrDefault(s => s.Id == schemeId) ?? throw Missing();
            if (old.IsMain) throw Conflict();
            var idStr = schemeId.ToString("D");
            foreach (var k in doc.Grants.Keys.ToArray())
                doc.Grants[k] = doc.Grants[k] with { DataSchemeIds = doc.Grants[k].DataSchemeIds.Where(x => x != idStr).ToArray() };
            return Task.FromResult(menu.DataSchemes.Remove(old));
        }, ct);

    // ─────────────── 组织 / 岗位 / 用户 三步法批量导入预览、导入提交与导出 ───────────────

    internal static object PreviewImport(BatchImportRequest request)
    {
        if (request.Type is not ("organize" or "position" or "user")) throw Invalid();
        var rows = request.Rows ?? [];
        if (rows.Length is 0 or > 1000) throw Invalid();

        var normalized = rows.Select((row, idx) =>
        {
            var clean = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (k, v) in row) clean[k.Trim()] = (v ?? "").Trim();
            return new { index = idx + 1, fields = clean };
        }).ToArray();

        return new { type = request.Type, total = normalized.Length, items = normalized };
    }

    internal async Task<object> CommitImportAsync(Guid tenant, string actor, BatchImportRequest request, CancellationToken ct)
    {
        if (request.Type is not ("organize" or "position" or "user")) throw Invalid();
        var rows = request.Rows ?? [];
        if (rows.Length is 0 or > 1000) throw Invalid();

        var successCount = 0;
        var failures = new List<object>();

        static string GetField(Dictionary<string, string?> dict, params string[] keys)
        {
            foreach (var k in keys)
            {
                foreach (var (dk, dv) in dict)
                {
                    if (string.Equals(dk.Trim().TrimStart('*'), k, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(dv))
                        return dv.Trim();
                }
            }
            return "";
        }

        if (request.Type == "organize")
        {
            for (var i = 0; i < rows.Length; i++)
            {
                var r = rows[i];
                try
                {
                    var parentText = GetField(r, "parentId", "上级组织");
                    var catText = GetField(r, "orgType", "category", "组织类型");
                    var name = GetField(r, "name", "fullName", "组织名称");
                    var code = GetField(r, "code", "enCode", "组织编码");
                    var sortStr = GetField(r, "sortOrder", "sortCode", "排序");
                    var desc = GetField(r, "description", "说明");

                    var orgType = catText switch
                    {
                        "集团" or "group" => "group",
                        "公司" or "company" => "company",
                        "子公司" or "sub" or "subsidiary" => "sub",
                        "部门" or "dept" or "department" => "dept",
                        "机构" or "agency" => "agency",
                        "机关" or "office" => "office",
                        "单位" or "unit" => "unit",
                        _ => throw new InvalidOperationException("组织类型无效，支持集团/公司/子公司/部门/机构/机关/单位")
                    };
                    if (string.IsNullOrWhiteSpace(name)) throw new InvalidOperationException("组织名称不能为空");

                    Guid? parentId = null;
                    if (!string.IsNullOrWhiteSpace(parentText) && parentText != "根节点" && parentText != "-1")
                    {
                        parentId = await ReadAsync(tenant, async db =>
                        {
                            var allOrgs = await db.Set<OrganizationRow>().AsNoTracking().ToDictionaryAsync(x => x.Id, ct).ConfigureAwait(false);
                            var metas = await db.Set<OrgNodeMetaRow>().AsNoTracking().Where(x => x.TenantId == tenant.ToString("D")).ToDictionaryAsync(x => x.OrganizationId, ct).ConfigureAwait(false);
                            foreach (var o in allOrgs.Values)
                            {
                                var path = BuildOrgFullPath(o, allOrgs);
                                var oCode = metas.GetValueOrDefault(o.Id)?.Code ?? "";
                                if (Guid.TryParse(parentText, out var gid) && gid == o.Id ||
                                    string.Equals(path, parentText, StringComparison.OrdinalIgnoreCase) ||
                                    string.Equals(o.Name, parentText, StringComparison.OrdinalIgnoreCase) ||
                                    string.Equals(oCode, parentText, StringComparison.OrdinalIgnoreCase))
                                    return (Guid?)o.Id;
                            }
                            return null;
                        }, ct).ConfigureAwait(false) ?? throw new InvalidOperationException($"找不到上级组织「{parentText}」");
                    }

                    _ = int.TryParse(sortStr, out var sortOrder);
                    await SaveOrganizationAsync(tenant, actor, null, new OrganizationInputView
                    {
                        ParentId = parentId,
                        OrgType = orgType,
                        Name = name,
                        Code = string.IsNullOrWhiteSpace(code) ? null : code,
                        SortOrder = sortOrder,
                        Description = desc
                    }, ct).ConfigureAwait(false);
                    successCount++;
                }
                catch (Exception ex) when (ex is ErrorException or InvalidOperationException)
                {
                    failures.Add(new { rowIndex = i + 1, fields = r, errorsInfo = FriendlyImportError(ex) });
                }
            }
        }
        else if (request.Type == "position")
        {
            for (var i = 0; i < rows.Length; i++)
            {
                var r = rows[i];
                try
                {
                    var orgText = GetField(r, "organizationId", "organizeId", "所属组织");
                    var parentPosText = GetField(r, "parentPositionId", "parentId", "上级岗位");
                    var name = GetField(r, "name", "fullName", "岗位名称");
                    var code = GetField(r, "code", "enCode", "岗位编码");
                    var condStr = GetField(r, "isCondition", "岗位约束");
                    var typesStr = GetField(r, "constraintTypes", "constraintType", "约束类型");
                    var userNumStr = GetField(r, "maxHolders", "userNum", "用户基数");
                    var permNumStr = GetField(r, "maxPermissions", "permissionNum", "权限基数");
                    var sortStr = GetField(r, "sortOrder", "sortCode", "排序");
                    var desc = GetField(r, "description", "说明");

                    if (string.IsNullOrWhiteSpace(orgText)) throw new InvalidOperationException("所属组织不能为空");
                    if (string.IsNullOrWhiteSpace(name)) throw new InvalidOperationException("岗位名称不能为空");

                    var resolved = await ReadAsync(tenant, async db =>
                    {
                        var allOrgs = await db.Set<OrganizationRow>().AsNoTracking().ToDictionaryAsync(x => x.Id, ct).ConfigureAwait(false);
                        var metas = await db.Set<OrgNodeMetaRow>().AsNoTracking().Where(x => x.TenantId == tenant.ToString("D")).ToDictionaryAsync(x => x.OrganizationId, ct).ConfigureAwait(false);
                        Guid? orgId = null;
                        foreach (var o in allOrgs.Values)
                        {
                            var path = BuildOrgFullPath(o, allOrgs);
                            var oCode = metas.GetValueOrDefault(o.Id)?.Code ?? "";
                            if (Guid.TryParse(orgText, out var gid) && gid == o.Id ||
                                string.Equals(path, orgText, StringComparison.OrdinalIgnoreCase) ||
                                string.Equals(o.Name, orgText, StringComparison.OrdinalIgnoreCase) ||
                                string.Equals(oCode, orgText, StringComparison.OrdinalIgnoreCase))
                            { orgId = o.Id; break; }
                        }
                        if (orgId is null) return (OrgId: (Guid?)null, ParentPosId: (Guid?)null, MissingParent: false);
                        if (string.IsNullOrWhiteSpace(parentPosText)) return (OrgId: orgId, ParentPosId: (Guid?)null, MissingParent: false);

                        var orgPositions = await db.Set<PositionRow>().AsNoTracking().Where(p => p.OrganizationId == orgId.Value && !p.IsDefault).ToArrayAsync(ct).ConfigureAwait(false);
                        var pMetas = await db.Set<OrgPositionMetaRow>().AsNoTracking().Where(x => x.TenantId == tenant.ToString("D")).ToDictionaryAsync(x => x.PositionId, ct).ConfigureAwait(false);
                        var matchedParent = orgPositions.FirstOrDefault(p =>
                            (Guid.TryParse(parentPosText, out var pgid) && pgid == p.Id) ||
                            string.Equals(p.Name, parentPosText, StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(pMetas.GetValueOrDefault(p.Id)?.Code, parentPosText, StringComparison.OrdinalIgnoreCase));
                        return (OrgId: orgId, ParentPosId: matchedParent?.Id, MissingParent: matchedParent is null);
                    }, ct).ConfigureAwait(false);

                    if (resolved.OrgId is null) throw new InvalidOperationException($"找不到所属组织「{orgText}」");
                    if (resolved.MissingParent) throw new InvalidOperationException($"在所属组织下找不到非默认上级岗位「{parentPosText}」");

                    var isCond = condStr is "true" or "1" or "启用" or "是";
                    var cTypes = new List<string>();
                    if (isCond && !string.IsNullOrWhiteSpace(typesStr))
                    {
                        if (typesStr.Contains("互斥", StringComparison.Ordinal) || typesStr.Contains("mutex", StringComparison.OrdinalIgnoreCase)) cTypes.Add("mutex");
                        if (typesStr.Contains("基数", StringComparison.Ordinal) || typesStr.Contains("cardinality", StringComparison.OrdinalIgnoreCase)) cTypes.Add("cardinality");
                        if (typesStr.Contains("先决", StringComparison.Ordinal) || typesStr.Contains("prerequisite", StringComparison.OrdinalIgnoreCase)) cTypes.Add("prerequisite");
                    }
                    int? maxH = int.TryParse(userNumStr, out var uh) && uh > 0 ? uh : null;
                    int? maxP = int.TryParse(permNumStr, out var up) && up > 0 ? up : null;
                    _ = int.TryParse(sortStr, out var sortOrder);

                    await SavePositionAsync(tenant, actor, null, new PositionInputView(
                        resolved.OrgId.Value,
                        resolved.ParentPosId,
                        name,
                        string.IsNullOrWhiteSpace(code) ? null : code,
                        false,
                        false,
                        [],
                        maxH,
                        [],
                        sortOrder,
                        isCond,
                        [.. cTypes],
                        maxP,
                        desc), ct).ConfigureAwait(false);
                    successCount++;
                }
                catch (Exception ex) when (ex is ErrorException or InvalidOperationException)
                {
                    failures.Add(new { rowIndex = i + 1, fields = r, errorsInfo = FriendlyImportError(ex) });
                }
            }
        }
        else
        {
            for (var i = 0; i < rows.Length; i++)
            {
                var r = rows[i];
                try
                {
                    var account = GetField(r, "account", "identifier", "账户", "账号");
                    var name = GetField(r, "displayName", "realName", "姓名");
                    var gender = GetField(r, "gender", "性别");
                    var posText = GetField(r, "position", "positionId", "所属岗位");
                    var roleText = GetField(r, "role", "roleId", "角色");
                    var statusText = GetField(r, "status", "enabledMark", "状态");
                    var sortStr = GetField(r, "sortOrder", "sortCode", "排序");

                    if (string.IsNullOrWhiteSpace(account)) throw new InvalidOperationException("账户不能为空");
                    if (string.IsNullOrWhiteSpace(name)) throw new InvalidOperationException("姓名不能为空");

                    var resolved = await ReadAsync(tenant, async db =>
                    {
                        var key = tenant.ToString("D");
                        var allOrgs = await db.Set<OrganizationRow>().AsNoTracking().ToDictionaryAsync(x => x.Id, ct).ConfigureAwait(false);
                        var orgPaths = allOrgs.Values.ToDictionary(x => x.Id, x => BuildOrgFullPath(x, allOrgs));
                        var allPos = await db.Set<PositionRow>().AsNoTracking().ToArrayAsync(ct).ConfigureAwait(false);
                        var pMetas = await db.Set<OrgPositionMetaRow>().AsNoTracking().Where(x => x.TenantId == key).ToDictionaryAsync(x => x.PositionId, ct).ConfigureAwait(false);
                        var rbac = ParseRbac(await db.Set<OrgRbacConfigRow>().FindAsync([key], ct).ConfigureAwait(false));

                        var posTokens = posText.Split([',', '，', ';', '；'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                        var matchedPosIds = new List<Guid>();
                        foreach (var tok in posTokens)
                        {
                            var found = allPos.FirstOrDefault(p =>
                                (Guid.TryParse(tok, out var gid) && gid == p.Id) ||
                                string.Equals(p.Name, tok, StringComparison.OrdinalIgnoreCase) ||
                                string.Equals(orgPaths.GetValueOrDefault(p.OrganizationId, "") + "/" + p.Name, tok, StringComparison.OrdinalIgnoreCase) ||
                                string.Equals(pMetas.GetValueOrDefault(p.Id)?.Code, tok, StringComparison.OrdinalIgnoreCase));
                            if (found is null) throw new InvalidOperationException($"找不到所属岗位「{tok}」");
                            matchedPosIds.Add(found.Id);
                        }

                        var roleTokens = roleText.Split([',', '，', ';', '；'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                        var matchedRoleIds = new List<Guid>();
                        foreach (var rtok in roleTokens)
                        {
                            var foundRole = rbac.Roles.FirstOrDefault(rl => rl.Category == "user" &&
                                ((Guid.TryParse(rtok, out var rgid) && rgid == rl.Id) ||
                                 string.Equals(rl.Name, rtok, StringComparison.OrdinalIgnoreCase) ||
                                 string.Equals(rl.Code, rtok, StringComparison.OrdinalIgnoreCase)));
                            if (foundRole is null) throw new InvalidOperationException($"找不到用户角色「{rtok}」");
                            matchedRoleIds.Add(foundRole.Id);
                        }

                        var rootOrgId = allOrgs.Values.FirstOrDefault(o => o.ParentId == null)?.Id;
                        return (PosIds: matchedPosIds.ToArray(), RoleIds: matchedRoleIds.ToArray(), RootOrgId: rootOrgId);
                    }, ct).ConfigureAwait(false);

                    var status = statusText switch
                    {
                        "禁用" or "disabled" or "0" => "disabled",
                        "锁定" or "locked" or "2" => "locked",
                        _ => "active"
                    };
                    _ = int.TryParse(sortStr, out var sortOrder);

                    await CreateMemberAsync(tenant, actor, new NewOrgMember(
                        Identifier: account,
                        DisplayName: name,
                        OrganizationId: resolved.PosIds.Length == 0 ? resolved.RootOrgId : null,
                        Account: account,
                        Email: NullIfEmpty(GetField(r, "email", "电子邮箱")),
                        Phone: NullIfEmpty(GetField(r, "phone", "mobilePhone", "手机号码")),
                        Gender: gender,
                        Rank: GetField(r, "rank", "ranks", "职级"),
                        SortOrder: sortOrder,
                        Status: status,
                        Description: GetField(r, "description", "说明"),
                        PositionIds: resolved.PosIds.Length > 0 ? resolved.PosIds : null,
                        RoleIds: resolved.RoleIds.Length > 0 ? resolved.RoleIds : null,
                        Nation: GetField(r, "nation", "民族"),
                        NativePlace: GetField(r, "nativePlace", "籍贯"),
                        EntryDate: NullIfEmpty(GetField(r, "entryDate", "入职时间")),
                        CertificateType: GetField(r, "certificateType", "certificatesType", "证件类型"),
                        CertificateNumber: GetField(r, "certificateNumber", "certificatesNumber", "证件号码"),
                        Education: GetField(r, "education", "文化程度"),
                        Birthday: NullIfEmpty(GetField(r, "birthday", "出生年月")),
                        OfficePhone: GetField(r, "officePhone", "telePhone", "办公电话"),
                        Landline: GetField(r, "landline", "办公座机"),
                        EmergencyContact: GetField(r, "emergencyContact", "urgentContacts", "紧急联系"),
                        EmergencyPhone: GetField(r, "emergencyPhone", "urgentTelePhone", "紧急电话"),
                        PostalAddress: GetField(r, "postalAddress", "通讯地址")), ct).ConfigureAwait(false);
                    successCount++;
                }
                catch (Exception ex) when (ex is ErrorException or InvalidOperationException)
                {
                    failures.Add(new { rowIndex = i + 1, fields = r, errorsInfo = FriendlyImportError(ex) });
                }
            }
        }

        return new
        {
            resultType = failures.Count == 0 ? 0 : 1,
            successCount,
            failCount = failures.Count,
            failures
        };
    }

    private static string? NullIfEmpty(string s) => string.IsNullOrWhiteSpace(s) ? null : s;

    private static string FriendlyImportError(Exception ex) => ex switch
    {
        InvalidOperationException ioe => ioe.Message,
        ErrorException ee when ee.Error.Code == PlatformErrors.Conflict => "编码、名称或账户与现有记录重复，或违反岗位/角色约束",
        ErrorException ee when ee.Error.Code == PlatformErrors.InputInvalid => "字段格式、层级深度或父子类型不符合规范",
        _ => "记录校验未通过"
    };

    internal Task<object> ExportDataAsync(Guid tenant, string type, string? fields, int? offset, int? limit, CancellationToken ct) =>
        ReadAsync<object>(tenant, async db =>
        {
            var key = tenant.ToString("D");
            var allOrgs = await db.Set<OrganizationRow>().AsNoTracking().OrderBy(x => x.Path).ToArrayAsync(ct).ConfigureAwait(false);
            var orgById = allOrgs.ToDictionary(x => x.Id);
            var orgPaths = allOrgs.ToDictionary(x => x.Id, x => BuildOrgFullPath(x, orgById));
            var rbac = ParseRbac(await db.Set<OrgRbacConfigRow>().FindAsync([key], ct).ConfigureAwait(false));

            if (type == "organize")
            {
                var metas = await db.Set<OrgNodeMetaRow>().AsNoTracking().Where(x => x.TenantId == key).ToDictionaryAsync(x => x.OrganizationId, ct).ConfigureAwait(false);
                var rows = allOrgs.Select(o => new Dictionary<string, string>
                {
                    ["parentId"] = o.ParentId is { } pid && orgPaths.TryGetValue(pid, out var pp) ? pp : "根节点",
                    ["orgType"] = OrgTypes.FirstOrDefault(t => t.Code == o.TypeCode).Name ?? o.TypeCode,
                    ["name"] = o.Name,
                    ["code"] = metas.GetValueOrDefault(o.Id)?.Code ?? "",
                    ["sortOrder"] = (metas.GetValueOrDefault(o.Id)?.SortOrder ?? 0).ToString(CultureInfo.InvariantCulture),
                    ["description"] = rbac.OrgNotes.GetValueOrDefault(o.Id.ToString("D"), "")
                }).ToArray();
                return new { type, rows };
            }

            if (type == "position")
            {
                // 导出岗位自动过滤排除默认岗位
                var positions = await db.Set<PositionRow>().AsNoTracking().Where(p => !p.IsDefault).OrderBy(p => p.Path).ToArrayAsync(ct).ConfigureAwait(false);
                var posById = positions.ToDictionary(p => p.Id);
                var metas = await db.Set<OrgPositionMetaRow>().AsNoTracking().Where(x => x.TenantId == key).ToDictionaryAsync(x => x.PositionId, ct).ConfigureAwait(false);
                var rows = positions.Select(p =>
                {
                    var m = metas.GetValueOrDefault(p.Id);
                    var c = NormalizeConstraints(m is null ? null : System.Text.Json.JsonSerializer.Deserialize<PositionConstraints>(m.ConstraintsJson, Json));
                    return new Dictionary<string, string>
                    {
                        ["organizationId"] = orgPaths.GetValueOrDefault(p.OrganizationId, ""),
                        ["parentPositionId"] = p.ParentId is { } pid && posById.TryGetValue(pid, out var pp) ? pp.Name : "",
                        ["name"] = p.Name,
                        ["code"] = m?.Code ?? "",
                        ["isCondition"] = c.IsCondition == true ? "启用" : "关闭",
                        ["constraintTypes"] = string.Join(",", (c.ConstraintTypes ?? []).Select(t => t switch { "mutex" => "互斥约束", "cardinality" => "基数约束", "prerequisite" => "先决约束", _ => t })),
                        ["mutexPositions"] = string.Join(",", (c.MutexPositionIds ?? []).Select(id => posById.GetValueOrDefault(id)?.Name ?? id.ToString("D"))),
                        ["maxHolders"] = c.MaxHolders?.ToString(CultureInfo.InvariantCulture) ?? "",
                        ["maxPermissions"] = c.MaxPermissions?.ToString(CultureInfo.InvariantCulture) ?? "",
                        ["prerequisitePositions"] = string.Join(",", (c.PrerequisitePositionIds ?? []).Select(id => posById.GetValueOrDefault(id)?.Name ?? id.ToString("D"))),
                        ["sortOrder"] = (m?.SortOrder ?? 0).ToString(CultureInfo.InvariantCulture),
                        ["description"] = c.Description ?? ""
                    };
                }).ToArray();
                return new { type, rows };
            }

            if (type == "user")
            {
                var query = db.Memberships.AsNoTracking().Where(x => !x.DirectoryDeleted && x.Status != "purged").OrderBy(x => x.DisplayName).ThenBy(x => x.Id);
                var memberRows = offset is { } off && limit is { } lim
                    ? await query.Skip(Math.Max(0, off)).Take(Math.Clamp(lim, 1, 500)).ToArrayAsync(ct).ConfigureAwait(false)
                    : await query.ToArrayAsync(ct).ConfigureAwait(false);
                var summaries = await MemberViewsAsync(db, tenant, memberRows, null, ct).ConfigureAwait(false);
                var profiles = await db.Set<UserProfileRow>().AsNoTracking()
                    .Where(p => memberRows.Select(m => m.Id).Contains(p.MembershipId))
                    .ToDictionaryAsync(p => p.MembershipId, ct).ConfigureAwait(false);

                var selectedKeys = string.IsNullOrWhiteSpace(fields)
                    ? null
                    : fields.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet(StringComparer.OrdinalIgnoreCase);

                var rows = summaries.Select(s =>
                {
                    var ext = ParseProfileExtensions(profiles.GetValueOrDefault(s.MembershipId)?.Extensions);
                    var full = new Dictionary<string, string>
                    {
                        ["position"] = string.Join(";", s.PositionFullNames ?? []),
                        ["role"] = string.Join(",", s.RoleNames ?? []),
                        ["account"] = s.Account,
                        ["displayName"] = s.DisplayName,
                        ["gender"] = s.Gender switch { "male" => "男", "female" => "女", _ => "保密" },
                        ["email"] = s.Email ?? "",
                        ["phone"] = s.Phone ?? "",
                        ["rank"] = ext.Rank ?? "",
                        ["nation"] = ext.Nation ?? "",
                        ["nativePlace"] = ext.NativePlace ?? "",
                        ["entryDate"] = ext.EntryDate ?? "",
                        ["certificateType"] = ext.CertificateType ?? "",
                        ["certificateNumber"] = ext.CertificateNumber ?? "",
                        ["education"] = ext.Education ?? "",
                        ["birthday"] = ext.Birthday ?? "",
                        ["officePhone"] = ext.OfficePhone ?? "",
                        ["landline"] = ext.Landline ?? "",
                        ["emergencyContact"] = ext.EmergencyContact ?? "",
                        ["emergencyPhone"] = ext.EmergencyPhone ?? "",
                        ["postalAddress"] = ext.PostalAddress ?? "",
                        ["status"] = s.Status switch { "disabled" => "禁用", "locked" => "锁定", _ => "启用" },
                        ["sortOrder"] = s.SortOrder.ToString(CultureInfo.InvariantCulture),
                        ["description"] = s.Description
                    };
                    if (selectedKeys is null) return full;
                    return full.Where(kv => selectedKeys.Contains(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value);
                }).ToArray();

                return new { type, rows };
            }

            throw Invalid();
        }, ct);
}
