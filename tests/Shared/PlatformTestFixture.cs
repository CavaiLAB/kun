using Kun.Audit;
using Kun.Runtime;
using Kun.Testing.Containers;

namespace Kun.Testing;

// 平台宿主与跨组件测试共用的数据库、仓库文件和审计链读取。
public abstract class PlatformTestFixture(PostgresFixture postgres)
{
    private protected static CancellationToken Ct => TestContext.Current.CancellationToken;
    // 主题类的主构造参数只转交基类；用例要直接用类夹具时经这里取，同一参数不在主题类里再捕获一份（CS9107）。
    private protected PostgresFixture Postgres => postgres;

    internal static string RepositoryRoot()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "Kun.slnx"))) root = root.Parent;
        return root?.FullName ?? throw new InvalidOperationException("找不到契约根目录。");
    }

    // 平台链上的全部记录：分页读到末尾（每页 200）。只读第一页时，链上记录一多，Assert.All 与「没有新增」恒真，Assert.Contains 与条数误报失败（S1-QA-024）。
    internal static async Task<List<AuditChainEntry>> ReadPlatformChain(IPluginContext source)
    {
        var entries = new List<AuditChainEntry>(); long after = 0;
        while (true)
        {
            var page = await source.Audit().ReadPlatformAsync(source, after, 200, cancellationToken: Ct);
            entries.AddRange(page);
            if (page.Count < 200) return entries;
            after = page[^1].Sequence;
        }
    }

    // 当前租户链上的全部记录：分页读到末尾（每页 200），调用方已进入要读的租户上下文。只读第一页时，链上记录一多，
    // 「不含」「全部满足」「先筛再断言」「条数不变」这几类断言看不到第一页之后的记录（S1-QA-027）。CRM 测试里对读回结果做这几类断言的读取都走这里。
    internal static async Task<List<AuditChainEntry>> ReadTenantChain(IAuditReader audit)
    {
        var entries = new List<AuditChainEntry>(); long after = 0;
        while (true)
        {
            var page = await audit.ReadAsync(after, 200, cancellationToken: Ct);
            entries.AddRange(page);
            if (page.Count < 200) return entries;
            after = page[^1].Sequence;
        }
    }
}
