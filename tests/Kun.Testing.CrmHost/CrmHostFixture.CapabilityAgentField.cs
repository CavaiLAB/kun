namespace Kun.Testing.CrmHost;

public abstract partial class CrmHostFixture
{
    private protected static readonly string[] AgentFields = ["sideEffect", "policyHint", "idempotent", "async", "requiredScopes", "requiredSecrets", "dataClassification", "costTier",
        "contractVersion", "schemaSha256", "audit", "agent"];
    // 探针只在 crm.admin scope 下可见；其余用例的令牌不带它，看到的仍是三条。
    private protected const string AgentFieldScopes = "crm.read crm.write crm.admin";
    private protected sealed record AgentFieldRow(Type Request, string Name, string SideEffect, string PolicyHint, bool Idempotent, string Async, string[] Scopes, string[] Secrets,
        string Classification, string CostTier, string ContractVersion, bool Audit, bool Expose, bool RequiresConfirmation);
    // 逐字段写明的期望值：create 写且幂等（audit 由写派生为 true）、get 显式 audit、list 只读不审计，三条其余取 [Capability] 的缺省；purge 每个字段都取非缺省值。
    private protected static readonly AgentFieldRow[] AgentFieldTable =
    [
        new(typeof(CreateCustomerCommand), "customer.create", "write", "allow", true, "none", ["crm.write"], [], "pii", "low", "crm-v1", true, true, false),
        new(typeof(GetCustomerQuery), "customer.get", "read", "allow", false, "none", ["crm.read"], [], "pii", "low", "crm-v1", true, true, false),
        new(typeof(ListCustomersQuery), "customer.list", "read", "allow", false, "none", ["crm.read"], [], "pii", "low", "crm-v1", false, true, false),
        new(typeof(PurgeCustomersCommand), "customer.purge", "destructive", "deny", true, "task", ["crm.admin"], ["crm-archive-key"], "internal", "high", "crm-admin-v1", true, false, true),
    ];
}
