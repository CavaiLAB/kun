namespace Kun.Lifecycle;

/// <summary>批准、拒绝或置为待决定。ExpectedSequence 是界面读取的现行决定序号，首次为零。</summary>
public sealed record FeatureChoice(string FeatureId, bool? Approved, string Basis, long ExpectedSequence);

/// <summary>独立的功能批准记录。目标版本、语义、默认值和适用层必须同时匹配，批准不能脱离目标范围。</summary>
public sealed record FeatureApproval(string TenantId, string PluginId, string Version, string FeatureId, bool? Approved,
    string Meaning, bool Required, bool Default, bool Platform, bool Tenant, string? SourceVersion, int? SourceRevision,
    int TargetRevision, string DecidedBy, string DecidedVia, DateTimeOffset DecidedAt, string Basis, long Sequence);
