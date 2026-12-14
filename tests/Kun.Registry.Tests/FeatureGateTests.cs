using System.Text;
using Kun.Plugin.Sdk;

namespace Kun.Registry.Tests;

public sealed class FeatureGateTests
{
    private const string Product = """
        {"deployment":"prod","components":[{"pluginId":"acme.link","version":"1.2.3","provider":"acme.link","providerVersion":"1.2.3","preinstalled":true,
        "features":{"link":{"meaning":"add-link","required":false,"default":false,"configurableBy":["platform","tenant"],"capabilities":["acme.link/add"]},
                    "view":{"meaning":"list-links","required":true,"default":true,"configurableBy":[],"capabilities":[]}},
        "allowed":["link","view"],"operations":{"link.create":{"featureId":"link"},"link.view":{"featureId":"view"}}}]}
        """;

    private const string Both = """["platform","tenant"]""";
    private static readonly FeatureSubject Subject = new("person", Guid.NewGuid().ToString("D"), "user");
    private static readonly FeatureBinding Link = new("acme.link", "1.2.3", "link");
    private static readonly FeatureRequest Request = new("link.create", Link, Subject);
    private static FeatureDelivery Parse(string source) => FeatureDelivery.Parse("prod", Encoding.UTF8.GetBytes(source), [("acme.link", "1.2.3")]);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static ValueTask<string?> Ready(FeatureRequest request, FeatureDelivery.Action action, CancellationToken ct) => ValueTask.FromResult<string?>(null);

    [Theory]
    [InlineData("prod", "other")]
    [InlineData("1.2.3", "2.0.0")]
    [InlineData("add-link", "")]
    [InlineData("link.view", "link.create")]
    [InlineData("list-links", "unknown/meaning")]
    [InlineData("true,\"default\":true", "true,\"default\":false")]
    [InlineData("true,\"configurableBy\":[]", "true,\"configurableBy\":[\"platform\"]")]
    [InlineData("[\"link\",\"view\"]", "[\"link\"]")]
    [InlineData("[\"link\",\"view\"]", "[\"view\",\"view\"]")]
    [InlineData("acme.link/add", "")]
    [InlineData("platform", "platform\",\"platform")]
    [InlineData("platform", "caller")]
    [InlineData("\"featureId\":\"link\"", "\"featureId\":\"gone\"")]
    [InlineData("\"featureId\":\"link\"", "\"featureId\":\"link\",\"anonymous\":true")]
    [InlineData("\"deployment\":\"prod\"", "\"deployment\":\"prod\",\"deployment\":\"prod\"")]
    public void 部署修订声明和绑定必须唯一可信(string from, string to) =>
        Assert.Throws<InvalidOperationException>(() => Parse(Product.Replace(from, to, StringComparison.Ordinal)));

    [Fact]
    public async Task 四种可配层按真值表执行_仅未设置才取默认_缺证明不放行()
    {
        foreach (var (layers, p, t) in new[] { (Both, true, true), ("[\"platform\"]", true, false), ("[\"tenant\"]", false, true), ("[]", false, false) })
            foreach (var fallback in new[] { false, true })
                foreach (var platform in new bool?[] { null, false, true })
                    foreach (var tenant in new bool?[] { null, false, true })
                    {
                        var product = Parse(Product.Replace(Both, layers, StringComparison.Ordinal)
                            .Replace("\"default\":false", fallback ? "\"default\":true" : "\"default\":false", StringComparison.Ordinal));
                        var expected = (p ? platform ?? (t || fallback) : t || fallback) && (!t || (tenant ?? fallback));
                        var reads = 0;
                        var gate = new FeatureEvaluation(product, TimeProvider.System, Ready, (_, _) =>
                        {
                            reads++;
                            return ValueTask.FromResult(new FeatureProof(p ? new(1, platform) : null, t ? new(1, tenant) : null));
                        });
                        Assert.Equal(expected, (await gate.EvaluateAsync(Request, null, Ct)).Allowed);
                        Assert.Equal(p || t ? 1 : 0, reads);
                        var missing = new FeatureEvaluation(product, TimeProvider.System, Ready, (_, _) => ValueTask.FromResult(new FeatureProof(null, null)));
                        Assert.Equal(!p && !t && fallback, (await missing.EvaluateAsync(Request, null, Ct)).Allowed);
                    }
    }

    [Fact]
    public async Task 不可用拒绝_必选查看跳过策略但不跳过前置检查_绑定丢失与原无关联操作区分()
    {
        var product = Parse(Product);
        var deny = false;
        var reads = 0;
        var gate = new FeatureEvaluation(product, TimeProvider.System, (_, _, _) => ValueTask.FromResult(deny ? "rejected" : null), (_, _) =>
        {
            reads++;
            throw new IOException();
        });
        var view = Request with { Binding = Link with { FeatureId = "view" }, Operation = "link.view" };
        Assert.True((await gate.EvaluateAsync(view, null, Ct)).Allowed);
        deny = true;
        Assert.False((await gate.EvaluateAsync(view, null, Ct)).Allowed);
        deny = false;
        Assert.False((await gate.EvaluateAsync(Request with { Subject = null }, null, Ct)).Allowed);
        Assert.False((await gate.EvaluateAsync(Request with { Subject = Subject with { TenantId = null } }, null, Ct)).Allowed);
        Assert.False((await gate.EvaluateAsync(Request with { Binding = null }, null, Ct)).Allowed);
        Assert.False((await gate.EvaluateAsync(Request with { Binding = view.Binding }, null, Ct)).Allowed);
        Assert.False((await gate.EvaluateAsync(Request with { Operation = "capability:acme.link/add", Binding = null }, null, Ct)).Allowed);
        Assert.True((await gate.EvaluateAsync(Request with { Binding = null, Operation = "legacy" }, null, Ct)).Allowed);
        Assert.Equal(0, reads);
        Assert.Equal("feature_policy_unverifiable", (await gate.EvaluateAsync(Request, null, Ct)).Reason);
        Assert.Equal(1, reads);
        var excluded = new FeatureEvaluation(Parse(Product.Replace("[\"link\",\"view\"]", "[\"view\"]", StringComparison.Ordinal)),
            TimeProvider.System, Ready, (_, _) => throw new IOException());
        Assert.Equal("feature_not_delivered", (await excluded.EvaluateAsync(Request, null, Ct)).Reason);
    }

    [Fact]
    public async Task 权威修订从发起计时_延迟响应过期拒绝_已知收窄不接受乱序和同号篡改()
    {
        var clock = new Clock();
        var product = Parse(Product);
        var proof = new FeatureProof(new(1, true), new(1, true));
        var delay = 2999;
        var service = new FeatureEvaluation(product, clock, Ready, (_, _) =>
        {
            clock.Advance(delay);
            return ValueTask.FromResult(proof);
        });
        Assert.True((await service.EvaluateAsync(Request, null, Ct)).Allowed);
        delay = 3000;
        Assert.False((await service.EvaluateAsync(Request, null, Ct)).Allowed);
        delay = 0;
        var rule = product.Rules("acme.link", "1.2.3").Single(x => x.FeatureId == "link");
        Assert.True(service.Observe(rule, null, new(2, false)));
        Assert.False((await service.EvaluateAsync(Request, null, Ct)).Allowed);
        proof = proof with { Platform = new(2, true) };
        Assert.False((await service.EvaluateAsync(Request, null, Ct)).Allowed);
        proof = proof with { Platform = new(2, false) };
        Assert.Equal("feature_disabled_platform", (await service.EvaluateAsync(Request, null, Ct)).Reason);
        proof = new(new(3, true), new(2, false));
        Assert.Equal("feature_disabled_tenant", (await service.EvaluateAsync(Request, null, Ct)).Reason);
        proof = proof with { Tenant = new(3, true) };
        Assert.True((await service.EvaluateAsync(Request, null, Ct)).Allowed);
    }

    [Fact]
    public void 发布不等于采用_收窄过期和放宽上报证据分别判断()
    {
        var clock = new Clock();
        var progress = new FeatureAdoption(clock);
        Assert.Equal("draft", progress.Inspect(0, null).State);
        progress.Committed(new(1, false), true, true);
        clock.Advance(2999);
        Assert.Equal("pending", progress.Inspect(1, null).State);
        progress.Committed(new(1, false), true, true);
        clock.Advance(1);
        Assert.Equal("effective", progress.Inspect(1, null).State);
        progress.Committed(new(2, true), false, true);
        Assert.Equal("feature_policy_unconfirmed", progress.Inspect(2, null).Diagnostic);
        Assert.Equal("pending", progress.Inspect(2, [new("a", 2), new("b", null)]).State);
        clock.Advance(3000);
        Assert.Equal("feature_policy_unconfirmed", progress.Inspect(2, [new("a", 2), new("b", null)]).Diagnostic);
        Assert.Equal("feature_policy_timeout", progress.Inspect(2, [new("a", 2), new("b", 1)]).Diagnostic);
        Assert.Equal("effective", progress.Inspect(2, [new("a", 2), new("b", 2)]).State);
        Assert.Equal("effective", progress.Inspect(2, [new("a", 1), new("b", 2)]).State);
        Assert.Equal("superseded", progress.Inspect(3, [new("a", 2)]).State);
    }

    private sealed class Clock : TimeProvider
    {
        private long _millis;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => _millis;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddMilliseconds(_millis);
        internal void Advance(long milliseconds) => _millis += milliseconds;
    }
}
