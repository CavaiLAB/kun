namespace Kun.Registry;

/// <summary>可信上报通道提供的在服执行路径；无上报时 Revision 为空。修订不能来自客户端。</summary>
public sealed record FeatureObservation(string Instance, long? Revision);

/// <summary>可选的在服证据来源，由受信宿主注册。返回全部相关路径，缺报时保留路径并将修订置空。</summary>
public interface IFeatureAdoptionSource
{
    /// <summary>读取本地已验证的在服快照，不使用请求参数和远端未认证的实例上报。</summary>
    IReadOnlyCollection<FeatureObservation> Serving(string deployment, string? tenantId, FeatureKey key);
}

/// <summary>发布确认状态机。时钟只从已核对提交的回执开始，不使用事务内更新时间或消息送达时间。</summary>
public sealed class FeatureAdoption(TimeProvider time)
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(3);
    private readonly TimeProvider _time = time ?? throw new ArgumentNullException(nameof(time));
    private readonly object _sync = new();
    private FeatureSetting? _target;
    private long _started;
    private bool _narrowing;
    private bool _bounded;
    private readonly Dictionary<string, long> _latest = new(StringComparer.Ordinal);

    /// <summary>只接受权威读回的修订；重复发布不推迟确认。倒序通知不允许复活旧状态。</summary>
    public void Committed(FeatureSetting target, bool narrowing, bool allPathsBounded)
    {
        ArgumentNullException.ThrowIfNull(target);
        lock (_sync)
        {
            if (target.Revision <= 0 || target.Revision == _target?.Revision && target != _target) throw new ArgumentException("发布修订冲突。", nameof(target));
            if (_target is not null && target.Revision <= _target.Revision) return;
            _target = target;
            _narrowing = narrowing;
            _bounded = allPathsBounded;
            _started = _time.GetTimestamp();
            _latest.Clear();
        }
    }

    /// <summary>清单来自可信在服实例发现。null 表示无机制，空清单表示尚无可核实的路径。不能用缺报推断落后。</summary>
    public FeaturePublication Inspect(long authoritativeRevision, IReadOnlyCollection<FeatureObservation>? serving)
    {
        lock (_sync)
        {
            if (_target is null) return new(new(0, null), false, "draft", null);
            FeaturePublication State(string state, string? code = null) => new(_target, true, state, code);
            if (_target.Revision != authoritativeRevision) return State("superseded");
            var expired = _time.GetElapsedTime(_started) >= Limit;
            var adopted = serving is { Count: > 0 };
            var lagging = false;
            if (serving is not null)
            {
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var path in serving)
                {
                    if (string.IsNullOrWhiteSpace(path.Instance) || !seen.Add(path.Instance) || path.Revision < 0)
                        throw new ArgumentException("执行路径证据无效。", nameof(serving));
                    if (path.Revision is { } revision)
                    {
                        if (revision > authoritativeRevision) return State("superseded");
                        _latest[path.Instance] = Math.Max(_latest.GetValueOrDefault(path.Instance), revision);
                    }
                    if (path.Revision is null) adopted = false;
                    else if (_latest[path.Instance] < authoritativeRevision) { adopted = false; lagging = true; }
                }
            }
            if (adopted) return State("effective");
            if (expired && lagging) return State("timeout", "feature_policy_timeout");
            if (_narrowing && _bounded && expired) return State("effective");
            if (!_narrowing && (serving is null || expired)) return State("unconfirmed", "feature_policy_unconfirmed");
            return State("pending");
        }
    }
}
