using Kun.Core.MultiTenancy;
using Kun.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace Kun.Identity.Server;

/// <summary>唯一发行方的协议与账号存储；必须经 Kun.Data 安全装配并使用独立受限数据库角色。</summary>
public sealed class IdentityDbContext(DbContextOptions<IdentityDbContext> options, ITenantContext tenant) : KunStrictDbContext(options, tenant)
{
    /// <summary>遵循组件的数据 schema 命名规则。</summary>
    public const string Schema = "plugin_kun_identity";
    internal DbSet<LogoutDelivery> LogoutDeliveries => Set<LogoutDelivery>();
    internal DbSet<PersonRow> Persons => Set<PersonRow>();
    internal DbSet<PersonIdentifierRow> Identifiers => Set<PersonIdentifierRow>();
    internal DbSet<PasswordHistoryRow> PasswordHistory => Set<PasswordHistoryRow>();
    internal DbSet<MembershipRow> Memberships => Set<MembershipRow>();
    internal DbSet<ExternalIdentityRow> ExternalIdentities => Set<ExternalIdentityRow>();
    internal DbSet<ClientRow> Clients => Set<ClientRow>();
    internal DbSet<SessionRow> Sessions => Set<SessionRow>();
    internal DbSet<LoginAuditRow> LoginAudits => Set<LoginAuditRow>();
    internal DbSet<LoginTicketRow> LoginTickets => Set<LoginTicketRow>();
    internal DbSet<CaptchaRow> Captchas => Set<CaptchaRow>();
    internal DbSet<ConsentRequestRow> ConsentRequests => Set<ConsentRequestRow>();
    internal DbSet<ConnectorFlowRow> ConnectorFlows => Set<ConnectorFlowRow>();
    internal DbSet<ConnectionUsageRow> ConnectionUsage => Set<ConnectionUsageRow>();
    internal DbSet<ConnectionUsageDay> ConnectionUsageDays => Set<ConnectionUsageDay>();
    internal DbSet<ConnectionGrantRow> ConnectionGrants => Set<ConnectionGrantRow>();
    internal DbSet<ConnectionRevocationRow> ConnectionRevocations => Set<ConnectionRevocationRow>();
    internal DbSet<TenantConnectorSettingRow> TenantConnectorSettings => Set<TenantConnectorSettingRow>();
    internal DbSet<DeliveryConfigRow> DeliveryConfig => Set<DeliveryConfigRow>();
    internal DbSet<LoginMethodConfigRow> LoginMethodConfig => Set<LoginMethodConfigRow>();
    internal DbSet<EnterpriseProfileConfigRow> EnterpriseProfileConfig => Set<EnterpriseProfileConfigRow>();
    internal DbSet<WechatBindingRow> WechatBindings => Set<WechatBindingRow>();
    /// <inheritdoc />
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.UseOpenIddict();
        DirectoryModel.Configure(modelBuilder);
        OrgConsoleModel.Configure(modelBuilder);
        modelBuilder.Entity<EnterpriseBindingRow>(entity =>
        {
            entity.ToTable("enterprise_binding", table =>
            {
                table.HasCheckConstraint("binding_singleton", "id = 1");
                table.HasCheckConstraint("binding_checkpoint", "step BETWEEN 1 AND 3");
            });
            entity.HasKey(row => row.Id);
            entity.Property(row => row.Id).ValueGeneratedNever();
            entity.Property(row => row.Step).IsConcurrencyToken();
        });
        modelBuilder.Entity<DeliveryConfigRow>(entity =>
        {
            entity.ToTable("delivery_config");
            entity.HasKey(row => row.Id);
            entity.Property(row => row.Id).ValueGeneratedNever();
            entity.Property(row => row.Document).HasColumnType("jsonb");
            entity.Property(row => row.Revision).IsConcurrencyToken();
            entity.HasData(new DeliveryConfigRow { Id = 1 });
        });
        // 登录方式的平台级设置：与集成中心同样是一行带修订号的文档，修订号 0 表示从没配过（按缺省值）。
        modelBuilder.Entity<LoginMethodConfigRow>(entity =>
        {
            entity.ToTable("login_method_config");
            entity.HasKey(row => row.Id);
            entity.Property(row => row.Id).ValueGeneratedNever();
            entity.Property(row => row.Document).HasColumnType("jsonb");
            entity.Property(row => row.Revision).IsConcurrencyToken();
            entity.HasData(new LoginMethodConfigRow { Id = 1 });
        });
        // 当前公司的企业信息档案（S1-IDP-055）：单行带修订号的全局文档，修订号 0 表示尚未设置。
        modelBuilder.Entity<EnterpriseProfileConfigRow>(entity =>
        {
            entity.ToTable("enterprise_profile_config");
            entity.HasKey(row => row.Id);
            entity.Property(row => row.Id).ValueGeneratedNever();
            entity.Property(row => row.Document).HasColumnType("jsonb");
            entity.Property(row => row.Revision).IsConcurrencyToken();
            entity.HasData(new EnterpriseProfileConfigRow { Id = 1 });
        });
        // 微信小程序快速登录绑定（S1-IDP-055）：只存 AppId 与 openid 的单向 SHA-256 摘要，不存原始 openid；关联已核验手机号标识。
        modelBuilder.Entity<WechatBindingRow>(entity =>
        {
            entity.ToTable("wechat_bindings");
            entity.HasKey(row => row.Id);
            entity.Property(row => row.Id).ValueGeneratedNever();
            entity.Property(row => row.AppId).HasMaxLength(64).IsRequired();
            entity.Property(row => row.OpenIdHash).HasMaxLength(64).IsRequired();
            entity.HasIndex(row => new { row.AppId, row.OpenIdHash }).IsUnique();
            entity.HasIndex(row => row.PersonId);
            entity.HasOne<PersonRow>().WithMany().HasForeignKey(row => row.PersonId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<PersonIdentifierRow>().WithMany().HasForeignKey(row => row.PhoneIdentifierId).OnDelete(DeleteBehavior.Restrict);
        });
        modelBuilder.Entity<LogoutDelivery>(entity =>
        {
            entity.ToTable("logout_deliveries"); entity.HasKey(row => row.Id);
            entity.Property(row => row.ClientId).HasMaxLength(100); entity.Property(row => row.Subject).HasMaxLength(200);
            entity.Property(row => row.SessionId).HasMaxLength(36);
            entity.HasIndex(row => new { row.ClientId, row.SessionId }).IsUnique();
        });
        modelBuilder.Entity<PersonRow>(entity =>
        {
            entity.ToTable("persons", table =>
            {
                table.HasCheckConstraint("ck_persons_status", "status IN ('active', 'disabled', 'locked', 'purged')");
                table.HasCheckConstraint("ck_persons_password_hash", "password_hash IS NULL OR password_hash LIKE '$argon2id$%'");
            });
            entity.HasKey(row => row.Id);
            entity.Property(row => row.Id).ValueGeneratedNever();
            entity.Property(row => row.DisplayName).HasMaxLength(200).IsRequired();
            entity.Property(row => row.Status).HasMaxLength(16).IsRequired();
            entity.Property(row => row.PasswordHash).HasMaxLength(512);
            entity.Property(row => row.FirstOperator).HasDefaultValue(false);
            entity.HasIndex(row => row.FirstOperator).HasFilter("first_operator").IsUnique();
            entity.Property(row => row.MfaFactors).HasColumnType("jsonb").HasDefaultValue("[]");
            entity.Property(row => row.TenantIds).HasColumnType("text[]");
            entity.Property(row => row.CreatedBy).HasMaxLength(200); entity.Property(row => row.UpdatedBy).HasMaxLength(200);
        });
        modelBuilder.Entity<PersonIdentifierRow>(entity =>
        {
            entity.ToTable("person_identifiers", table => table.HasCheckConstraint("ck_person_identifiers_kind", "kind IN ('phone', 'email', 'username')"));
            entity.HasKey(row => row.Id);
            entity.Property(row => row.Kind).HasMaxLength(16).IsRequired();
            entity.Property(row => row.Value).HasMaxLength(320).IsRequired();
            entity.Property(row => row.CreatedAt).HasDefaultValueSql("now()");
            // 同一标识同一时刻只属于一个有效 Person；解绑（软删除）后释放。
            entity.HasIndex(row => new { row.Kind, row.Value }).IsUnique().HasFilter("is_deleted = false");
            entity.HasIndex(row => row.PersonId);
            entity.HasOne<PersonRow>().WithMany().HasForeignKey(row => row.PersonId).OnDelete(DeleteBehavior.Restrict);
        });
        modelBuilder.Entity<PasswordHistoryRow>(entity =>
        {
            entity.ToTable("password_history"); entity.HasKey(row => row.Id);
            entity.Property(row => row.Hash).HasMaxLength(512).IsRequired();
            entity.HasIndex(row => new { row.PersonId, row.CreatedAt });
            entity.HasOne<PersonRow>().WithMany().HasForeignKey(row => row.PersonId).OnDelete(DeleteBehavior.Restrict);
        });
        modelBuilder.Entity<MembershipRow>(entity =>
        {
            entity.ToTable("memberships", table => table.HasCheckConstraint("ck_memberships_status", "status IN ('active', 'disabled', 'locked', 'purged')"));
            entity.HasKey(row => row.Id);
            entity.Property(row => row.Id).ValueGeneratedNever();
            entity.Property(row => row.TenantId).HasMaxLength(36);
            entity.Property(row => row.Account).HasMaxLength(64).IsRequired();
            entity.Property(row => row.DisplayName).HasMaxLength(200).IsRequired();
            entity.Property(row => row.Status).HasMaxLength(16).IsRequired();
            entity.Property(row => row.Profile).HasMaxLength(64);
            entity.Property(row => row.CreatedBy).HasMaxLength(200); entity.Property(row => row.UpdatedBy).HasMaxLength(200);
            entity.HasIndex(row => new { row.TenantId, row.PersonId }).IsUnique();
            entity.HasIndex(row => new { row.TenantId, row.Account }).IsUnique();
            entity.HasOne<PersonRow>().WithMany().HasForeignKey(row => row.PersonId).OnDelete(DeleteBehavior.Restrict);
        });
        modelBuilder.Entity<ExternalIdentityRow>(entity =>
        {
            entity.ToTable("external_identities"); entity.HasKey(row => row.Id);
            entity.Property(row => row.TenantId).HasMaxLength(36);
            entity.Property(row => row.ConnectorId).HasMaxLength(100).IsRequired();
            entity.Property(row => row.Subject).HasMaxLength(256).IsRequired();
            entity.Property(row => row.UnionId).HasMaxLength(256);
            entity.Property(row => row.CreatedAt).HasDefaultValueSql("now()");
            entity.HasIndex(row => new { row.TenantId, row.ConnectorId, row.Subject }).IsUnique().HasFilter("is_deleted = false");
            entity.HasIndex(row => row.MembershipId);
            entity.HasOne<MembershipRow>().WithMany().HasForeignKey(row => row.MembershipId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<PersonRow>().WithMany().HasForeignKey(row => row.PersonId).OnDelete(DeleteBehavior.Restrict);
        });
        modelBuilder.Entity<ClientRow>(entity =>
        {
            entity.ToTable("clients", table => table.HasCheckConstraint("ck_clients_type", "type IN ('confidential', 'public', 'machine', 'agent')"));
            entity.HasKey(row => row.ClientId);
            entity.Property(row => row.ClientId).HasMaxLength(100);
            entity.Property(row => row.Type).HasMaxLength(16).IsRequired();
            entity.Property(row => row.DeviceType).HasMaxLength(16).IsRequired();
            entity.Property(row => row.RedirectUris).HasColumnType("jsonb"); entity.Property(row => row.Scopes).HasColumnType("jsonb"); entity.Property(row => row.Resources).HasColumnType("jsonb");
            entity.Property(row => row.TenantId).HasMaxLength(36).IsRequired(false);
            entity.Property(row => row.PluginId).HasMaxLength(128);
            entity.Property(row => row.Status).HasMaxLength(16).IsRequired();
        });
        modelBuilder.Entity<SessionRow>(entity =>
        {
            entity.ToTable("sessions"); entity.HasKey(row => row.Id);
            entity.Property(row => row.Id).ValueGeneratedNever();
            entity.Property(row => row.TenantId).HasMaxLength(36).IsRequired(false);
            entity.Property(row => row.ClientId).HasMaxLength(100).IsRequired();
            entity.Property(row => row.DeviceType).HasMaxLength(16).IsRequired();
            entity.Property(row => row.Acr).HasMaxLength(16);
            entity.Property(row => row.RemoteAddress).HasMaxLength(64); entity.Property(row => row.UserAgent).HasMaxLength(256);
            entity.Property(row => row.RevokeReason).HasMaxLength(32);
            entity.Property(row => row.RevokedBy).HasMaxLength(300);
            entity.HasIndex(row => row.PersonId).HasFilter("revoked_at IS NULL");
            entity.HasIndex(row => row.TenantId).HasFilter("revoked_at IS NULL");
            // 待处理的吊销旁路：处理器按吊销时间顺序领取，处理完成后不再出现在索引里。
            entity.HasIndex(row => row.RevokedAt).HasFilter("revoked_at IS NOT NULL AND revocation_processed_at IS NULL").HasDatabaseName("ix_sessions_pending_revocation");
            // 客户端自己的会话：对账按授权记录找还有效的那些；浏览器会话（两列为空）不进这个索引。
            entity.Property(row => row.AuthorizationId).HasMaxLength(100);
            entity.Ignore(row => row.OwnedByClient);
            entity.HasIndex(row => row.AuthorizationId).HasFilter("authorization_id IS NOT NULL AND revoked_at IS NULL").HasDatabaseName("ix_sessions_client_authorization");
            entity.HasOne<PersonRow>().WithMany().HasForeignKey(row => row.PersonId).OnDelete(DeleteBehavior.Restrict);
        });
        modelBuilder.Entity<LoginAuditRow>(entity =>
        {
            entity.ToTable("login_audits"); entity.HasKey(row => row.Id);
            entity.Property(row => row.Stage).HasMaxLength(24).IsRequired();
            entity.Property(row => row.Outcome).HasMaxLength(32).IsRequired();
            entity.Property(row => row.Reason).HasMaxLength(64);
            entity.Property(row => row.TenantId).HasMaxLength(36).IsRequired(false);
            entity.Property(row => row.IdentifierKind).HasMaxLength(16); entity.Property(row => row.IdentifierMasked).HasMaxLength(64);
            entity.Property(row => row.ClientId).HasMaxLength(100); entity.Property(row => row.Method).HasMaxLength(64);
            entity.Property(row => row.RemoteAddress).HasMaxLength(64); entity.Property(row => row.UserAgent).HasMaxLength(256);
            entity.Property(row => row.SessionHash).HasMaxLength(16); entity.Property(row => row.TraceId).HasMaxLength(32);
            entity.HasIndex(row => new { row.PersonId, row.OccurredAt }); entity.HasIndex(row => row.OccurredAt);
        });
        modelBuilder.Entity<LoginTicketRow>(entity =>
        {
            entity.ToTable("login_tickets", table => table.HasCheckConstraint("ck_login_tickets_purpose", "purpose IN ('selection', 'password_change', 'connector')"));
            entity.HasKey(row => row.TokenHash);
            entity.Property(row => row.Purpose).HasMaxLength(16).IsRequired();
            entity.Property(row => row.ClientId).HasMaxLength(100).IsRequired();
            entity.Property(row => row.DeviceType).HasMaxLength(16).IsRequired();
            entity.Property(row => row.TenantId).HasMaxLength(36).IsRequired(false);
            entity.Property(row => row.Choices).HasColumnType("text[]");
            entity.Property(row => row.Acr).HasMaxLength(16);
            entity.Property(row => row.Reason).HasMaxLength(64);
            entity.Property(row => row.RemoteAddress).HasMaxLength(64); entity.Property(row => row.UserAgent).HasMaxLength(256);
            entity.HasIndex(row => row.ExpiresAt);
        });
        modelBuilder.Entity<CaptchaRow>(entity =>
        {
            entity.ToTable("login_captchas"); entity.HasKey(row => row.Id);
            entity.Property(row => row.Id).ValueGeneratedNever();
            entity.HasIndex(row => row.ExpiresAt);
        });
        modelBuilder.Entity<ConsentRequestRow>(entity =>
        {
            entity.ToTable("consent_requests", table => table.HasCheckConstraint("ck_consent_requests_status", "status IN ('pending', 'allowed', 'denied')"));
            entity.HasKey(row => row.BindingHash);
            entity.Property(row => row.ClientId).HasMaxLength(100).IsRequired();
            entity.Property(row => row.RedirectUri).HasMaxLength(2048).IsRequired();
            entity.Property(row => row.Subject).HasMaxLength(200).IsRequired();
            entity.Property(row => row.TenantId).HasMaxLength(36).IsRequired(false);
            entity.Property(row => row.Status).HasMaxLength(8).IsRequired();
            entity.HasIndex(row => row.FlowHash).IsUnique();
            entity.HasIndex(row => row.ExpiresAt);
        });
        modelBuilder.Entity<ConnectorFlowRow>(entity =>
        {
            entity.ToTable("connector_flows", table =>
            {
                table.HasCheckConstraint("ck_connector_flows_status",
                    "status IN ('pending', 'processing', 'bind', 'completed', 'failed', 'cancelled')");
                table.HasCheckConstraint("ck_connector_flows_purpose",
                    "purpose IN ('login', 'connection')");
            });
            entity.HasKey(row => row.Id);
            entity.Property(row => row.Id).ValueGeneratedNever();
            entity.Property(row => row.Purpose).HasMaxLength(16).HasDefaultValue(ConnectorFlowRow.LoginPurpose).IsRequired();
            entity.Property(row => row.ConnectorId).HasMaxLength(64).IsRequired();
            entity.Property(row => row.TenantId).HasMaxLength(36);
            entity.Property(row => row.ClientId).HasMaxLength(256).IsRequired();
            entity.Property(row => row.DeviceType).HasMaxLength(16).IsRequired();
            entity.Property(row => row.ReturnUrl).HasMaxLength(2048);
            entity.Property(row => row.Nonce).HasMaxLength(64).IsRequired();
            entity.Property(row => row.ExpectedIssuer).HasMaxLength(2048);
            entity.Property(row => row.IssuerParameterSupported).HasDefaultValue(false);
            entity.Property(row => row.RequestedScopes).HasColumnType("text[]");
            entity.Property(row => row.Status).HasMaxLength(16).IsRequired();
            entity.Property(row => row.ErrorCode).HasMaxLength(64); entity.Property(row => row.ErrorDetail).HasMaxLength(200);
            entity.Property(row => row.ExternalIssuer).HasMaxLength(512); entity.Property(row => row.ExternalSubject).HasMaxLength(256);
            entity.Property(row => row.ExternalUnionId).HasMaxLength(256); entity.Property(row => row.ExternalProfile).HasColumnType("jsonb");
            entity.Property(row => row.RemoteAddress).HasMaxLength(64); entity.Property(row => row.UserAgent).HasMaxLength(256);
            entity.HasIndex(row => row.StateHash).IsUnique();
            entity.HasIndex(row => row.ExpiresAt);
        });
        modelBuilder.Entity<ConnectionGrantRow>(entity =>
        {
            entity.ToTable("connection_grants", table =>
            {
                table.HasCheckConstraint("ck_connection_grants_status", "status IN ('active', 'reauth_required', 'disconnecting')");
                table.HasCheckConstraint("ck_connection_grants_reauth_reason",
                    "reauth_reason IS NULL OR reauth_reason IN ('refresh_rejected', 'upstream_unauthorized', 'registration_changed', 'token_write_failed')");
            });
            entity.HasKey(row => row.Id);
            entity.Property(row => row.Id).ValueGeneratedNever();
            entity.Property(row => row.TenantId).HasMaxLength(36).IsRequired();
            entity.Property(row => row.ConnectorId).HasMaxLength(40).IsRequired();
            entity.Property(row => row.Issuer).HasMaxLength(2048).IsRequired();
            entity.Property(row => row.Resource).HasMaxLength(2048).IsRequired();
            entity.Property(row => row.ClientId).HasMaxLength(256).IsRequired();
            entity.Property(row => row.Scopes).HasColumnType("text[]").IsRequired();
            entity.Property(row => row.TokenRef).HasMaxLength(512).IsRequired();
            entity.Property(row => row.Status).HasMaxLength(24).IsRequired();
            entity.Property(row => row.ReauthReason).HasMaxLength(32);
            entity.Property(row => row.RevokeReason).HasMaxLength(32);
            entity.Property(row => row.RevokedBy).HasMaxLength(200);
            entity.Property(row => row.UpstreamRevocation).HasMaxLength(16);
            entity.HasIndex(row => new { row.TenantId, row.MembershipId, row.ConnectorId })
                .IsUnique()
                .HasFilter("status <> 'disconnecting'")
                .HasDatabaseName("ix_connection_grants_active_member_connector");
            entity.HasIndex(row => new { row.TenantId, row.ConnectorId, row.Status });
            entity.HasIndex(row => new { row.TenantId, row.ConnectedAt, row.Id });
            entity.HasOne<MembershipRow>().WithMany().HasForeignKey(row => new { row.TenantId, row.MembershipId })
                .HasPrincipalKey(member => new { member.TenantId, member.Id }).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<PersonRow>().WithMany().HasForeignKey(row => row.PersonId).OnDelete(DeleteBehavior.Restrict);
        });
        modelBuilder.Entity<ConnectionUsageRow>(entity =>
        {
            entity.ToTable("connection_usage", table => table.HasCheckConstraint("ck_connection_usage_counts",
                "requests >= refused + upstream_errors AND refused >= 0 AND upstream_errors >= 0"));
            entity.HasKey(row => new { row.TenantId, row.MembershipId, row.ConnectorId, row.Date });
            entity.Property(row => row.TenantId).HasMaxLength(36);
            entity.Property(row => row.ConnectorId).HasMaxLength(40);
            entity.HasIndex(row => new { row.TenantId, row.Date, row.ConnectorId });
        });
        modelBuilder.Entity<ConnectionStreamSlot>(entity =>
        {
            entity.ToTable("connection_stream_slots");
            entity.HasKey(row => new { row.TenantId, row.MembershipId, row.Slot });
            entity.Property(row => row.TenantId).HasMaxLength(36);
        });
        modelBuilder.Entity<ConnectionUsageDay>(entity =>
        {
            entity.ToTable("connection_usage_days");
            entity.HasKey(row => new { row.Date, row.OwnerTenantId });
        });
        modelBuilder.Entity<ConnectionRevocationRow>(entity =>
        {
            entity.ToTable("connection_revocations");
            entity.HasKey(row => row.GrantId);
            entity.Property(row => row.GrantId).ValueGeneratedNever();
            entity.Property(row => row.UpstreamResult).HasMaxLength(16);
            entity.HasIndex(row => new { row.NextAttemptAt, row.CreatedAt });
        });
        modelBuilder.Entity<TenantConnectorSettingRow>(entity =>
        {
            entity.ToTable("tenant_connector_settings");
            entity.HasKey(row => row.Id);
            entity.Property(row => row.Id).ValueGeneratedNever();
            entity.Property(row => row.TenantId).HasMaxLength(36).IsRequired();
            entity.Property(row => row.ConnectorId).HasMaxLength(40).IsRequired();
            entity.Property(row => row.Revision).IsConcurrencyToken();
            entity.Property(row => row.UpdatedBy).HasMaxLength(200);
            entity.HasIndex(row => new { row.TenantId, row.ConnectorId }).IsUnique();
        });
    }
}

internal sealed class LogoutDelivery
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public string ClientId { get; set; } = "";
    public string Subject { get; set; } = "";
    public string SessionId { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset NextAttemptAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? DeliveredAt { get; set; }
    public int Attempts { get; set; }
}

internal sealed class DeliveryConfigRow
{
    public int Id { get; set; }
    public long Revision { get; set; }
    public string Document { get; set; } = "{}";
}

internal sealed class LoginMethodConfigRow
{
    public int Id { get; set; }
    public long Revision { get; set; }
    public string Document { get; set; } = "{}";
}

internal sealed class EnterpriseProfileConfigRow
{
    public int Id { get; set; }
    public long Revision { get; set; }
    public string Document { get; set; } = "{}";
}

internal sealed class WechatBindingRow
{
    public Guid Id { get; set; }
    public string AppId { get; set; } = "";
    public string OpenIdHash { get; set; } = "";
    public Guid PersonId { get; set; }
    public Guid PhoneIdentifierId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset LastUsedAt { get; set; }
}
