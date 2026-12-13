using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Kun.Identity.Server.Tests;

public sealed class IdentityMigrationTests
{
    [Fact]
    public void 企业组织工作包的跨租户表与生产快照一致()
    {
        using var context = new IdentityDesignTimeFactory().CreateDbContext([]);
        Assert.False(context.Database.HasPendingModelChanges());
        var sql = context.GetService<IMigrator>().GenerateScript("20261208055649_EnterpriseAndWechatBindings");
        foreach (var table in new[] { "org_spaces", "org_node_meta", "org_position_meta", "org_rbac_config", "org_invitations",
            "org_join_applications", "operation_audit_entries", "notification_messages", "notification_rules_config", "agent_services_config",
            "mcp_managed_connectors", "mcp_tool_snapshots", "marketplace_sources", "marketplace_packages", "marketplace_releases",
            "tenant_plugin_policies", "marketplace_submissions", "member_plugin_installations" })
        {
            Assert.Contains($"CREATE TABLE plugin_kun_identity.{table} (", sql, StringComparison.Ordinal);
            Assert.DoesNotContain($"ALTER TABLE plugin_kun_identity.{table} FORCE ROW LEVEL SECURITY", sql, StringComparison.Ordinal);
        }
        Assert.Contains("CREATE UNIQUE INDEX ix_org_invitations_token_hash", sql, StringComparison.Ordinal);
        Assert.Contains("CREATE UNIQUE INDEX ix_operation_audit_entries_sequence", sql, StringComparison.Ordinal);
    }

    [Fact]
    public void 协议持久表和后通道队列有完整迁移且模型无漂移()
    {
        using var context = new IdentityDesignTimeFactory().CreateDbContext([]);
        Assert.False(context.Database.HasPendingModelChanges());
        Assert.Equal(20, context.Database.GetMigrations().Count());
        Assert.Contains("20261213184036_BindDefaultEnterprise", context.Database.GetMigrations());
        var script = context.GetService<IMigrator>().GenerateScript();
        Assert.Contains("plugin_kun_identity", script, StringComparison.Ordinal);
        Assert.Contains("logout_deliveries", script, StringComparison.Ordinal);
        Assert.Contains("CREATE TABLE plugin_kun_identity.enterprise_binding (", script, StringComparison.Ordinal);
        Assert.Contains("CONSTRAINT binding_singleton CHECK (id = 1)", script, StringComparison.Ordinal);
        Assert.Contains("CONSTRAINT binding_checkpoint CHECK (step BETWEEN 1 AND 3)", script, StringComparison.Ordinal);
        Assert.Contains("CREATE TRIGGER guard_enterprise_binding BEFORE UPDATE OR DELETE", script, StringComparison.Ordinal);
        Assert.Contains("CREATE TABLE plugin_kun_identity.delivery_config (", script, StringComparison.Ordinal);
        Assert.Contains("INSERT INTO plugin_kun_identity.delivery_config", script, StringComparison.Ordinal);
        // 登录方式的平台级设置（S1-IDP-053）：与集成中心同样是一行带修订号的文档，修订号 0 表示从没配过；全局表，不启用 RLS。
        Assert.Contains("CREATE TABLE plugin_kun_identity.login_method_config (", script, StringComparison.Ordinal);
        Assert.Contains("INSERT INTO plugin_kun_identity.login_method_config (id, document, revision)", script, StringComparison.Ordinal);
        Assert.DoesNotContain("ALTER TABLE plugin_kun_identity.login_method_config ENABLE ROW LEVEL SECURITY", script, StringComparison.Ordinal);
        Assert.Contains("CREATE TABLE plugin_kun_identity.enterprise_profile_config (", script, StringComparison.Ordinal);
        Assert.Contains("INSERT INTO plugin_kun_identity.enterprise_profile_config (id, document, revision)", script, StringComparison.Ordinal);
        Assert.DoesNotContain("ALTER TABLE plugin_kun_identity.enterprise_profile_config ENABLE ROW LEVEL SECURITY", script, StringComparison.Ordinal);
        Assert.Contains("CREATE TABLE plugin_kun_identity.wechat_bindings (", script, StringComparison.Ordinal);
        Assert.DoesNotContain("ALTER TABLE plugin_kun_identity.wechat_bindings ENABLE ROW LEVEL SECURITY", script, StringComparison.Ordinal);
        Assert.Contains("open_iddict_tokens", script, StringComparison.Ordinal);
    }

    [Fact]
    public void 账号模型表齐全且只有租户表启用行级安全()
    {
        using var context = new IdentityDesignTimeFactory().CreateDbContext([]);
        var script = context.GetService<IMigrator>().GenerateScript();
        foreach (var table in new[] { "persons", "person_identifiers", "password_history", "memberships", "external_identities", "clients", "sessions", "login_audits", "login_tickets", "login_captchas" })
            Assert.Contains($"CREATE TABLE plugin_kun_identity.{table} (", script, StringComparison.Ordinal);
        Assert.Contains("CREATE UNIQUE INDEX ix_persons_first_operator", script, StringComparison.Ordinal);
        Assert.Contains("WHERE first_operator", script, StringComparison.Ordinal);
        // Membership 与外部身份是租户表：强制 RLS，且有宽松放行 + 严格租户守卫两条策略；Person 及其凭据、会话、审计是全局表，不启用 RLS。
        // directory_revisions（S1-IDP-010）是租户目录修订与目录事件的载体，同样是租户表；connection_grants 与 tenant_connector_settings（S1-IDP-049）同样是租户表。
        foreach (var table in new[] { "memberships", "external_identities", "organizations", "positions", "org_types", "groups", "member_relations", "user_profiles", "directory_revisions", "connection_grants", "tenant_connector_settings", "connection_stream_slots", "connection_usage" })
        {
            Assert.Contains($"ALTER TABLE plugin_kun_identity.{table} FORCE ROW LEVEL SECURITY;", script, StringComparison.Ordinal);
            Assert.Contains($"CREATE POLICY kun_tenant_guard ON plugin_kun_identity.{table} AS RESTRICTIVE", script, StringComparison.Ordinal);
        }
        Assert.Equal(13, script.Split("FORCE ROW LEVEL SECURITY", StringSplitOptions.None).Length - 1);
        // 手机、邮箱、用户名唯一且解绑（软删除）后释放；同一人在同一租户只有一个成员身份。
        Assert.Contains("ix_person_identifiers_kind_value", script, StringComparison.Ordinal);
        Assert.Contains("ix_memberships_tenant_id_person_id", script, StringComparison.Ordinal);
        Assert.Contains("ix_external_identities_tenant_id_connector_id_subject", script, StringComparison.Ordinal);
    }

    [Fact]
    public void 连接器代持授权表齐全_授权记录与启用状态强制RLS_收回队列全局_流程表区分用途()
    {
        using var context = new IdentityDesignTimeFactory().CreateDbContext([]);
        var script = context.GetService<IMigrator>().GenerateScript();
        Assert.Contains("CREATE TABLE plugin_kun_identity.connection_grants (", script, StringComparison.Ordinal);
        Assert.Contains("CREATE TABLE plugin_kun_identity.tenant_connector_settings (", script, StringComparison.Ordinal);
        Assert.Contains("CREATE TABLE plugin_kun_identity.connection_revocations (", script, StringComparison.Ordinal);
        Assert.DoesNotContain("ALTER TABLE plugin_kun_identity.connection_revocations ENABLE ROW LEVEL SECURITY", script, StringComparison.Ordinal);
        Assert.Contains("ix_connection_grants_active_member_connector", script, StringComparison.Ordinal);
        Assert.Contains("WHERE status <> 'disconnecting'", script, StringComparison.Ordinal);
        Assert.Contains("ck_connector_flows_purpose", script, StringComparison.Ordinal);
        Assert.Contains("purpose IN ('login', 'connection')", script, StringComparison.Ordinal);
    }

    [Fact]
    public void 授权确认记录表是全局表_一次请求一条_流程编号唯一_只存哈希()
    {
        using var context = new IdentityDesignTimeFactory().CreateDbContext([]);
        var script = context.GetService<IMigrator>().GenerateScript();
        // 公开客户端的授权确认记录（S1-IDP-045）：主键是这一次请求的绑定哈希，流程编号的哈希唯一；与登录票据一样不启用 RLS，租户只是可空的属性。
        Assert.Contains("CREATE TABLE plugin_kun_identity.consent_requests (", script, StringComparison.Ordinal);
        Assert.DoesNotContain("ALTER TABLE plugin_kun_identity.consent_requests ENABLE ROW LEVEL SECURITY", script, StringComparison.Ordinal);
        Assert.Contains("CONSTRAINT pk_consent_requests PRIMARY KEY (binding_hash)", script, StringComparison.Ordinal);
        Assert.Contains("CREATE UNIQUE INDEX ix_consent_requests_flow_hash", script, StringComparison.Ordinal);
        Assert.Contains("status IN ('pending', 'allowed', 'denied')", script, StringComparison.Ordinal);
    }

    [Fact]
    public void 会话表记下客户端自己的会话由哪份浏览器会话批准而来_两列可空_加列不回填()
    {
        using var context = new IdentityDesignTimeFactory().CreateDbContext([]);
        // 只看这一个迁移的脚本。
        var script = context.GetService<IMigrator>().GenerateScript("20261201031414_ConsentRequests", "20261201170022_ClientSessions");
        // 公开客户端自己的会话（S1-IDP-047）：origin_session_id 记批准它的浏览器会话，authorization_id 记对应的协议授权记录；
        // 两列都可空、没有缺省值，加列以前的行都是浏览器会话，不用回填。
        Assert.Contains("ALTER TABLE plugin_kun_identity.sessions ADD origin_session_id uuid;", script, StringComparison.Ordinal);
        Assert.Contains("ALTER TABLE plugin_kun_identity.sessions ADD authorization_id character varying(100);", script, StringComparison.Ordinal);
        // 对账按授权记录找还有效的客户端会话：只索引这类行。
        Assert.Contains("CREATE INDEX ix_sessions_client_authorization ON plugin_kun_identity.sessions (authorization_id) WHERE authorization_id IS NOT NULL AND revoked_at IS NULL;", script, StringComparison.Ordinal);
        Assert.DoesNotContain("UPDATE ", script, StringComparison.Ordinal);
    }

    [Fact]
    public void 连接器流程表是全局表_state唯一_登录票据接受连接器用途()
    {
        using var context = new IdentityDesignTimeFactory().CreateDbContext([]);
        var script = context.GetService<IMigrator>().GenerateScript();
        // 回调按 state 找流程时租户还不确定，所以流程表不启用 RLS（与会话、登录票据相同），只存 state 与浏览器密钥的哈希。
        Assert.Contains("CREATE TABLE plugin_kun_identity.connector_flows (", script, StringComparison.Ordinal);
        Assert.DoesNotContain("ALTER TABLE plugin_kun_identity.connector_flows ENABLE ROW LEVEL SECURITY", script, StringComparison.Ordinal);
        Assert.Contains("ix_connector_flows_state_hash", script, StringComparison.Ordinal);
        Assert.Contains("ck_connector_flows_status", script, StringComparison.Ordinal);
        Assert.Contains("purpose IN ('selection', 'password_change', 'connector')", script, StringComparison.Ordinal);
        // 票据与流程记下认证所依据的身份修订；可空，加列之前的行没有这个值，按失效处理。
        Assert.Contains("ALTER TABLE plugin_kun_identity.login_tickets ADD person_revision bigint;", script, StringComparison.Ordinal);
        Assert.Contains("ALTER TABLE plugin_kun_identity.connector_flows ADD person_revision bigint;", script, StringComparison.Ordinal);
    }
}
