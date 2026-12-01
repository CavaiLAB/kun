// 第 4 部分「CLI 与规格」与第 7 部分「设计与路线」的生成器（docs-site.md §2、§6）。
// - design/：逐文件镜像仓库 docs/，路径改为小写短横线、README.md 改为 index.md，链接改写为站内路由；
// - cli/：把 docs/prd/specs/component-model.md 按二级标题拆成页面，不另写内容。
// 两个目录都不进 Git，构建前由 sources-plugin.ts 调用重新生成。
import fs from 'node:fs';
import path from 'node:path';
import { DEFAULT_BRANCH, OWNER_REPO, PLATFORM_DOCS_ROOT, REPO_ROOT, githubUrl, parseFrontmatter, plainText, repoFileDate, repoPath, rewriteLinks, splitFrontmatter, toPosix, type GeneratedFile, type LinkResolver, yamlString } from './repo.ts';
import { firstParagraph, truncate } from './sync-kun-docs.ts';

export const COMPONENT_MODEL_SPEC = 'docs/prd/specs/component-model.md';
export const INTERNAL_DESIGN_DOCS = new Set([
  'docs/ops/k3s-control-plane-recovery.md',
  'docs/ops/staging-first-deploy.md',
  'docs/research/baseline-digest.md',
]);
const internalDesignDocNames = [...INTERNAL_DESIGN_DOCS].map((source) => path.posix.basename(source));

// 以下来源仍按原文留在仓库。公开镜像只保留设计、原则与交付目标。
const publicDesignEdits: Record<string, ReadonlyArray<readonly [prefix: string, replacement?: string]>> = {
  'docs/adr/ADR-003-kernel-boundary-s1-services.md': [
    ['部署现实是三节点 K3s', '独立服务会增加部署和运维成本。参考平台内核 11 万行加公共层反向依赖业务实体，是边界失守的反例（基线 P §1.3）。'],
  ],
  'docs/adr/ADR-010-gateway-layers.md': [
    ['现网有两个 IngressClass', '业务入口和模型入口各自选择对应的 IngressClass。经边缘终止 TLS 后，网关只信任已配置的代理转发信息。'],
    ['`Kun.Gateway` 是 YARP 反代', 'Kun 网关提供 YARP 反向代理、身份换签、限流和 gRPC-Web，部署边界与加固要求见下节。'],
    ['- **每服务独立网关**', '- **每服务独立网关**：增加部署资源与运维成本。放弃。'],
    ['过渡态（2026-10-06）：集群内无 cert-manager'],
    ['- 现有的网关宿主接不了这条流量'],
    ['  1. 路由只按路径匹配'],
    ['  2. 一个宿主只有一个登录回调地址'],
    ['  3. 带着会话 Cookie 的非 GET 请求'],
    ['  4. 长连接空闲满'],
    ['- 实测的边界：测的是'],
    ['代价：工作区服务成了直接面向浏览器的入口', '工作区入口自行配置可信代理、限流、审计与会话存储，可复用 Kun 提供的组件。'],
  ],
  'docs/adr/ADR-015-model-gateway.md': [
    ['模型服务网关是本期唯一的 AI 范围', '本期人工智能范围集中在模型服务网关，主要包括模型路由、消费凭据、配额、计量和账单。'],
    ['［下游智能体平台］已落地可直接复用的契约与控制面', '模型目录契约描述模态、工具、上下文与成本档。业务 API 网关与模型服务网关为不同职责，模型使用量按约定进入计量。'],
    ['- 负面：Qian 的模型能力受制于', '- 负面：模型能力依赖可用推理资源和适配器维护。'],
    ['过渡态（2026-10-06）：推理层为'],
    ['- 【S1-DEC-049（2026-11-27）：原表第 13 条照建议定了 GPUStack', '- S1-DEC-049（2026-11-27）：GPUStack 优先部署在平台集群外的专门机器上。'],
  ],
  'docs/adr/ADR-017-deployment.md': [
    ['Kun 仓库没有 Dockerfile', '部署约定以 K3s、Kustomize 和 Argo CD 为基础。发布使用不可变事件和镜像摘要，先执行迁移，再推进发布与冒烟验证，保留供应链证据。'],
    ['治理缺口：无 ResourceQuota'],
    ['- 部署约定已在［下游智能体平台］生产运行', '- 沿用既有部署约定可以降低迁移与运维成本。'],
    ['- 不以 per-tenant namespace 为默认', '- 不以 per-tenant namespace 为默认。共享与 RLS 是数据层默认（ADR-004），另提供高隔离与私有化档位。'],
    ['- 独立节点池是在', '- 独立节点池用于缩小故障域。达到明确的隔离阈值后再考虑拆分集群。'],
    ['- 治理缺口必须在多租户上线前补齐', '- 多租户上线前验收资源、网络和告警策略，降低工作负载相互影响的风险。'],
    ['- 负面：共用集群意味着', '- 负面：共用集群会扩大共同故障域，额外的基础依赖也会增加运维成本。'],
    ['过渡态（2026-10-06）：业务 ns 无 NetworkPolicy'],
    ['产品负责人通过 [S1-DEC-033]', 'S1-DEC-033 记录了验证阶段可使用的同进程形状。拆分部署与发布链按 §2，完整平台的发布验收按 §9。'],
    ['- 这是只用于 staging 的过渡形状'],
    ['- 原因：拆分部署下运营开户与审核通过'],
    ['- 【经 S1-DEC-041 D3 修订：单机版作为写明的例外采用这个形状', '单机版的适用范围见 §13。'],
    ['- 升级：系统组件修订 Job 激活新版本后', '- 升级：系统组件修订 Job 激活新版本后，把租户的开通记录与默认权限策略一同对齐到镜像版本。回切时反向对齐（S1-DEP-013）。'],
  ],
  'docs/platform-roadmap.md': [
    ['| Apollo 隐性成本', '| Apollo 隐性成本 | 需要运维 MySQL 与客户端 | 分环境规划运行方式，自研 provider，首发 2.5.x |'],
    ['| 现网单点与治理缺失'],
  ],
  'docs/prd/07-s1-foundation.md': [
    ['初始过渡态（2026-10-06）：当时 Kun 无 Apollo', '配置边界见 ADR-007。平台复用 Kun.Configuration.Apollo，配置引导与降级流程见[运维手册](../ops/configuration-runbook.md)，生产部署见 7.17。'],
    ['- 可信代理：`ForwardedHeaders.KnownNetworks`', '- 可信代理：使用 `ForwardedHeaders.KnownNetworks` 和入口的可信代理配置限制转发头来源。'],
    ['过渡态（2026-10）：Kun.Gateway 可执行亦可作库'],
    ['过渡态（2026-10）：现网 K3s 上没有 RabbitMQ'],
    ['过渡态（2026-10）：现网 Higress'],
    ['**设计理念**。沿用 部署仓库', '**设计理念**。部署采用分层、GitOps、不可变制品、迁移 Job 先行与供应链证据（ADR-017）。平台使用独立命名空间与专用基础服务，按环境配置网络策略与配额，K3s 交付物从平台清单生成。'],
    ['- 配置：Kustomize 只注入引导项', '- 配置：Kustomize 注入配置中心引导项和 Secret 文件，按环境维护部署基线。'],
    ['- 数据层：每环境专属 PG 16', '- 数据层：各环境使用专属 PostgreSQL、Redis 与 RabbitMQ，PostgreSQL 使用 schema-per-service 与 RLS。'],
    ['- 可观测：OTel Collector → 现网 LGTM', '- 可观测：使用 OTel Collector 采集信号，配置基础告警。'],
    ['- 环境：同集群按 ns 分 staging / prod', '- 环境：按命名空间区分环境，生产按物理故障域配置独立节点池。'],
    ['过渡态（2026-10）：现网无 Apollo'],
  ],
  'docs/prd/13-security.md': [
    ['| G13 | Infisical 为纸面权威'],
  ],
};

/** docs/ 的二级目录在侧栏里的名字与顺序；没列出的目录排在后面、用目录名。 */
const DESIGN_DIRS: Array<{ name: string; label: string }> = [
  { name: 'adr', label: '架构决策（ADR）' },
  { name: 'prd', label: '产品需求（PRD）' },
  { name: 'research', label: '调研基线' },
];

/** docs/ 根目录下的文件在侧栏里的名字与顺序。 */
const DESIGN_ROOT_FILES: Array<{ file: string; label: string }> = [
  { file: 'README.md', label: '文档索引' },
  { file: 'ROADMAP.md', label: '路线图' },
];

/** component-model.md 的哪些二级标题成为 /cli/ 下的哪一页；其余章节（运行时、seam、安全等）只在设计镜像里。 */
export const CLI_PAGES: Array<{ section: number; slug: string; title: string; description: string }> = [
  { section: 9, slug: 'commands', title: 'qian 命令', description: 'qian CLI 的十个命令、npx 一键形式、安装过程、幂等与回滚、管理面端点。' },
  { section: 3, slug: 'plugin-json', title: '组件清单 plugin.json', description: '.qian-plugin/plugin.json 的示例、字段逐项表与 JSON Schema 骨架。' },
  { section: 2, slug: 'layout', title: '组件文件夹布局', description: '组件文件夹的目录树、表面一览、无代码组件与带代码组件。' },
  { section: 4, slug: 'surfaces', title: '声明式表面的文件格式', description: 'skills、agents、commands、hooks、MCP、tools、ui 与 patch 的文件格式。' },
  { section: 7, slug: 'profile-patch', title: 'profile、组合包与 patch', description: '分层模型、qian.profile.yml、组合包、qian.patch.yml 与 dump-config 输出。' },
  { section: 8, slug: 'marketplace-json', title: '目录市场 marketplace.json', description: '.qian/marketplace.json 的示例、字段表、多市场优先级与社区发现。' },
  { section: 10, slug: 'validation', title: '校验与 TCK', description: '清单与表面校验器、运行时语义 TCK 与 CI 门禁。' },
];

// ---------------------------------------------------------------- 路径与路由

/** 仓库里的平台文档与已有站点路由。框架参考页由发布标签单独生成。 */
const platformAliases: Record<string, string> = {
  'docs/platform-overview.md': 'docs/README.md',
  'docs/platform-roadmap.md': 'docs/ROADMAP.md',
  'docs/adr/decisions.md': 'docs/adr/README.md',
};

function designSource(repoRelPath: string): string {
  return platformAliases[repoRelPath] ?? repoRelPath;
}

function isPlatformSource(rel: string): boolean {
  return !INTERNAL_DESIGN_DOCS.has(rel) &&
    !/^docs\/(?:adr\/kun\/|(?:guides|security|design)\/|(?:architecture|agent-support|getting-started)\.md$)/.test(rel);
}

/** docs/ 下的源文件 → design/ 下的页面路径，如 docs/adr/ADR-015-x.md → adr/adr-015-x.md。 */
export function designPagePath(repoRelPath: string): string {
  const rel = designSource(toPosix(repoRelPath));
  if (!rel.startsWith('docs/') || !rel.endsWith('.md')) {
    throw new Error(`不是 docs/ 下的 Markdown：${repoRelPath}`);
  }
  const parts = rel.slice('docs/'.length).split('/');
  const file = parts.pop() ?? '';
  const name = file === 'README.md' ? 'index.md' : file.toLowerCase();
  return [...parts.map((p) => p.toLowerCase()), name].join('/');
}

/** docs/ 下的源文件 → 站内路由，如 /design/adr/adr-015-x、/design/adr/。 */
export function designRoute(repoRelPath: string): string {
  const page = designPagePath(repoRelPath).replace(/\.md$/, '');
  if (page === 'index') return '/design/';
  return page.endsWith('/index') ? `/design/${page.slice(0, -'index'.length)}` : `/design/${page}`;
}

/**
 * 源文件里的相对链接 → 站内路由（目标在 docs/ 内且有对应页面）或 GitHub 地址（其余仓库文件）。
 * 目标不存在时报错：docs/ 的链接已由 check_docs.py 把关，到这里还断说明两边规则不一致。
 */
export function makeDocsResolver(sourceRepoRel: string, repoRoot: string = PLATFORM_DOCS_ROOT, repositoryRoot: string = REPO_ROOT): LinkResolver {
  return (href) => {
    if (/^[a-z][a-z0-9+.-]*:/i.test(href) || href.startsWith('//') || href.startsWith('/')) return null;
    if (href.startsWith('#')) return null;
    const hashAt = href.indexOf('#');
    const rawPath = hashAt === -1 ? href : href.slice(0, hashAt);
    const anchor = hashAt === -1 ? '' : href.slice(hashAt);
    const abs = path.resolve(repoRoot, path.dirname(sourceRepoRel), decodeURI(rawPath));
    const rel = toPosix(path.relative(repoRoot, abs));
    const sourcePath = repoPath(rel, repoRoot, repositoryRoot);
    if (sourcePath === '..' || sourcePath.startsWith('../') || path.isAbsolute(sourcePath)) {
      throw new Error(`${sourceRepoRel}：链接指向仓库之外 ${href}`);
    }
    if (!fs.existsSync(abs)) {
      throw new Error(`${sourceRepoRel}：链接目标不存在 ${href}`);
    }
    const isDir = fs.statSync(abs).isDirectory();
    if (rel.startsWith('docs/') || rel === 'docs') {
      if (!isDir && rel.endsWith('.md') && isPlatformSource(rel)) return designRoute(rel) + anchor;
      const landing = rel === 'docs' ? 'platform-overview.md' : rel === 'docs/adr' ? 'decisions.md' : 'README.md';
      const readme = path.join(abs, landing);
      if (isDir && isPlatformSource(toPosix(path.relative(repoRoot, readme))) && fs.existsSync(readme)) return designRoute(toPosix(path.relative(repoRoot, readme))) + anchor;
    }
    return githubUrl(sourcePath, isDir) + anchor;
  };
}

// ---------------------------------------------------------------- design/

export function listDocsSources(repoRoot: string = PLATFORM_DOCS_ROOT): string[] {
  const docsDir = path.join(repoRoot, 'docs');
  const out: string[] = [];
  const walk = (dir: string) => {
    for (const entry of fs.readdirSync(dir, { withFileTypes: true })) {
      const full = path.join(dir, entry.name);
      if (entry.isDirectory()) walk(full);
      else if (entry.name.endsWith('.md')) out.push(toPosix(path.relative(repoRoot, full)));
    }
  };
  walk(docsDir);
  return out.filter(isPlatformSource).sort();
}

function sourceNote(repoRelPath: string, sourceRoot: string): string {
  const sourcePath = repoPath(repoRelPath, sourceRoot);
  return `> 本页由构建脚本镜像自仓库 [\`${sourcePath}\`](${githubUrl(sourcePath, false)})，请修改源文件，不要改本页。`;
}

/** 在第一个一级标题之后插入一段说明；没有一级标题时放在正文最前。 */
function insertAfterTitle(body: string, block: string): string {
  const lines = body.split('\n');
  const h1 = lines.findIndex((l) => /^#\s/.test(l));
  if (h1 === -1) return `${block}\n\n${body}`;
  lines.splice(h1 + 1, 0, '', block);
  return lines.join('\n');
}

export function mirrorDoc(repoRelPath: string, source: string, repoRoot: string = PLATFORM_DOCS_ROOT): string {
  const { frontmatter, body } = splitFrontmatter(source);
  const edits = publicDesignEdits[repoRelPath] ?? [];
  const lines = body.split('\n');
  for (const [prefix, replacement] of edits) {
    const index = lines.findIndex((line) => line.startsWith(prefix));
    if (index < 0 || lines.findIndex((line, i) => i > index && line.startsWith(prefix)) >= 0) {
      throw new Error(`${repoRelPath}：发布范围规则需要复核（${prefix}）`);
    }
    lines[index] = replacement ?? '';
  }

  // 源仓库的文档目录与去向表会列出内部材料，公开镜像只保留公开条目。
  const publicBody = lines
    .filter((line) => !line.trimStart().startsWith('|') || !internalDesignDocNames.some((name) => line.includes(name)))
    .join('\n')
    .replace(/`([^`\n]+)`/g, (span, value: string) =>
      internalDesignDocNames.includes(path.posix.basename(value)) ? '内部资料' : span);
  const rewritten = rewriteLinks(publicBody, makeDocsResolver(repoRelPath, repoRoot));
  const note = publicBody === body ? sourceNote(repoRelPath, repoRoot) : '> 本页由仓库文档整理成公开版。';
  const withNote = insertAfterTitle(rewritten, note);
  return `---\n${designFrontmatter(repoRelPath, frontmatter, publicBody, repoRoot)}\n---\n${withNote}`;
}

const DESIGN_FRONTMATTER_KEYS = new Set(['title', 'description', 'part', 'project', 'audience', 'updated', 'source']);

/**
 * 镜像页的 frontmatter（docs-site.md §4）：站点必填字段由本脚本填写——title 取源文件 frontmatter 的 title 或一级标题，
 * description 取首段（去标记、截到 120 字），updated 取源文件最后提交日期，source 指回仓库；源文件自带的其它字段
 * （ADR 的 status、date、decision_id 等）原样保留。
 */
export function designFrontmatter(repoRelPath: string, sourceFrontmatter: string, body: string, repoRoot: string = PLATFORM_DOCS_ROOT): string {
  const own = sourceFrontmatter ? parseFrontmatter(sourceFrontmatter) : {};
  const ownTitle = typeof own.title === 'string' ? own.title.trim() : '';
  const h1 = /^#\s+(.+)$/m.exec(body)?.[1]?.trim() ?? '';
  const title = ownTitle || h1 || path.basename(repoRelPath, '.md');
  const ownDescription = typeof own.description === 'string' ? own.description.trim() : '';
  // 首段跳过引用块（ADR 开头常是「> 2026-10-07 经 ADR-021 修订…」这类说明）
  const description = ownDescription || truncate(plainText(firstParagraph(body.replace(/^>.*$/gm, ''))) || title);
  const lines = [
    `title: ${yamlString(title)}`,
    `description: ${yamlString(description)}`,
    'part: design',
    repoRelPath === 'docs/prd/specs/frontend.md' ? 'project: qian' : 'project: platform',
    'audience: [decision-maker, developer]',
    `updated: ${repoFileDate(repoRelPath, repoRoot)}`,
    `source: ${yamlString(`${OWNER_REPO}@${DEFAULT_BRANCH}:${repoPath(repoRelPath, repoRoot)}`)}`,
  ];
  for (const line of sourceFrontmatter.split('\n')) {
    const key = /^([A-Za-z_][\w-]*):/.exec(line)?.[1];
    if (key && !DESIGN_FRONTMATTER_KEYS.has(key)) lines.push(line);
  }
  return lines.join('\n');
}

/** 侧栏文字：ADR 用「编号 + 冒号前的短标题」，其余用一级标题。 */
export function sidebarLabel(repoRelPath: string, source: string): string {
  const { frontmatter, body } = splitFrontmatter(source);
  const adr = /ADR-(\d{3})/.exec(path.basename(repoRelPath));
  if (adr) {
    const title = /^title:\s*(.+)$/m.exec(frontmatter)?.[1]?.trim() ?? '';
    const short = title.split(/[：:]/)[0]?.trim();
    return short ? `ADR-${adr[1]} ${short}` : `ADR-${adr[1]}`;
  }
  const h1 = /^#\s+(.+)$/m.exec(body)?.[1]?.trim();
  return h1 ?? path.basename(repoRelPath, '.md');
}

type MetaItem = string | { type: 'file' | 'dir'; name: string; label: string; collapsible?: boolean; collapsed?: boolean };

export function syncDesign(repoRoot: string = PLATFORM_DOCS_ROOT): GeneratedFile[] {
  const actualSources = listDocsSources(repoRoot);
  const sources = actualSources.map(designSource);
  const files: GeneratedFile[] = [];
  const labels = new Map<string, string>();
  for (const rel of actualSources) {
    const source = fs.readFileSync(path.join(repoRoot, rel), 'utf8');
    files.push({ path: designPagePath(rel), content: mirrorDoc(rel, source, repoRoot) });
    labels.set(designSource(rel), sidebarLabel(designSource(rel), source));
  }

  // 侧栏：每个目录一份 _meta.json，目录首页（README → index）排第一。
  const byDir = new Map<string, string[]>();
  const allDirs = new Set<string>(['docs']);
  for (const rel of sources) {
    const dir = path.posix.dirname(rel);
    byDir.set(dir, [...(byDir.get(dir) ?? []), rel]);
    for (let d = dir; d !== 'docs' && d !== '.'; d = path.posix.dirname(d)) allDirs.add(d);
  }
  const subDirsOf = (dir: string) => {
    const names = new Set<string>();
    for (const s of sources) {
      if (!s.startsWith(`${dir}/`)) continue;
      const rest = s.slice(dir.length + 1).split('/');
      if (rest.length > 1 && rest[0]) names.add(rest[0]);
    }
    return [...names].sort();
  };

  for (const dir of allDirs) {
    const items: MetaItem[] = [];
    const filesHere = byDir.get(dir) ?? [];
    const fileItem = (rel: string, label?: string): MetaItem => ({
      type: 'file',
      name: path.posix.basename(designPagePath(rel), '.md'),
      label: label ?? labels.get(rel) ?? rel,
    });
    if (dir === 'docs') {
      for (const { file, label } of DESIGN_ROOT_FILES) {
        if (filesHere.includes(`docs/${file}`)) items.push(fileItem(`docs/${file}`, label));
      }
      for (const rel of filesHere) {
        if (!DESIGN_ROOT_FILES.some((f) => `docs/${f.file}` === rel)) items.push(fileItem(rel));
      }
    } else {
      const readme = `${dir}/README.md`;
      if (filesHere.includes(readme)) items.push(fileItem(readme, '概览'));
      for (const rel of filesHere) if (rel !== readme) items.push(fileItem(rel));
    }
    const subDirs = subDirsOf(dir);
    const ordered = dir === 'docs'
      ? [...DESIGN_DIRS.map((d) => d.name).filter((n) => subDirs.includes(n)), ...subDirs.filter((n) => !DESIGN_DIRS.some((d) => d.name === n))]
      : subDirs;
    for (const name of ordered) {
      const label = DESIGN_DIRS.find((d) => d.name === name && dir === 'docs')?.label ?? (name === 'specs' ? '专题规格' : name);
      items.push({ type: 'dir', name: name.toLowerCase(), label, collapsible: true, collapsed: dir === 'docs' });
    }
    const metaPath = dir === 'docs' ? '_meta.json' : `${dir.slice('docs/'.length).toLowerCase()}/_meta.json`;
    files.push({ path: metaPath, content: `${JSON.stringify(items, null, 2)}\n` });
  }
  return files;
}

// ---------------------------------------------------------------- cli/

export interface SpecSection {
  number: number;
  heading: string;
  body: string;
}

/** 按二级标题切分（跳过代码块内的 ##），返回带编号的章节；编号取标题开头的「N.」。 */
export function splitSections(markdown: string): SpecSection[] {
  const lines = markdown.split('\n');
  const sections: SpecSection[] = [];
  let current: { number: number; heading: string; lines: string[] } | null = null;
  let fence: string | null = null;
  for (const line of lines) {
    const marker = /^\s*(`{3,}|~{3,})/.exec(line);
    if (marker) {
      const token = marker[1] ?? '';
      if (fence === null) fence = token;
      else if (token[0] === fence[0] && token.length >= fence.length) fence = null;
    }
    const h2 = fence === null && !marker ? /^##\s+(.+)$/.exec(line) : null;
    if (h2) {
      if (current) sections.push({ number: current.number, heading: current.heading, body: current.lines.join('\n') });
      const heading = (h2[1] ?? '').trim();
      const num = /^(\d+)\./.exec(heading);
      current = { number: num ? Number(num[1]) : -1, heading, lines: [] };
      continue;
    }
    current?.lines.push(line);
  }
  if (current) sections.push({ number: current.number, heading: current.heading, body: current.lines.join('\n') });
  return sections;
}

/** 标题整体升一级（### → ##），代码块内不动。 */
export function promoteHeadings(markdown: string): string {
  let fence: string | null = null;
  return markdown
    .split('\n')
    .map((line) => {
      const marker = /^\s*(`{3,}|~{3,})/.exec(line);
      if (marker) {
        const token = marker[1] ?? '';
        if (fence === null) fence = token;
        else if (token[0] === fence[0] && token.length >= fence.length) fence = null;
        return line;
      }
      if (fence !== null) return line;
      return /^#{3,6}\s/.test(line) ? line.slice(1) : line;
    })
    .join('\n');
}

export function syncCli(repoRoot: string = PLATFORM_DOCS_ROOT): GeneratedFile[] {
  const specPath = path.join(repoRoot, COMPONENT_MODEL_SPEC);
  const { body } = splitFrontmatter(fs.readFileSync(specPath, 'utf8'));
  const sections = splitSections(body);
  const specRoute = designRoute(COMPONENT_MODEL_SPEC);
  const docsResolver = makeDocsResolver(COMPONENT_MODEL_SPEC, repoRoot);
  // 章节内的「#锚点」指回设计镜像里的完整规格。
  const resolver: LinkResolver = (href) => (href.startsWith('#') ? `${specRoute}${href}` : docsResolver(href));
  const files: GeneratedFile[] = [];
  for (const page of CLI_PAGES) {
    const section = sections.find((s) => s.number === page.section);
    if (!section) {
      throw new Error(`${COMPONENT_MODEL_SPEC} 里找不到第 ${page.section} 节，/cli/${page.slug} 无法生成；改了章节编号请同步 CLI_PAGES。`);
    }
    const content = rewriteLinks(promoteHeadings(section.body), resolver).replace(/\n+---\s*$/, '').trim();
    files.push({
      path: `${page.slug}.md`,
      content: [
        '---',
        `title: ${yamlString(page.title)}`,
        `description: ${yamlString(page.description)}`,
        'part: cli',
        'project: platform',
        'audience: [developer]',
        `updated: ${repoFileDate(COMPONENT_MODEL_SPEC, repoRoot)}`,
        '---',
        '',
        `# ${page.title}`,
        '',
        `> 本页由构建脚本同步自 [组件模型规格 §${page.section}](${specRoute})（仓库 \`${repoPath(COMPONENT_MODEL_SPEC, repoRoot)}\`），不另写；请修改规格源文件。`,
        '',
        content,
        '',
      ].join('\n'),
    });
  }
  const list = CLI_PAGES.map((p) => `| [${p.title}](/cli/${p.slug}) | §${p.section} | ${p.description} |`).join('\n');
  files.push({
    path: 'index.md',
    content: [
      '---',
      `title: ${yamlString('CLI 与规格')}`,
      `description: ${yamlString('qian 命令与 plugin.json、marketplace.json、profile / patch 的字段参考，从组件模型规格同步。')}`,
      'part: cli',
      'project: platform',
      'audience: [developer]',
      `updated: ${repoFileDate(COMPONENT_MODEL_SPEC, repoRoot)}`,
      '---',
      '',
      '# CLI 与规格',
      '',
      `本部分从[组件模型规格](${specRoute})同步生成，规格是唯一真相源；运行时模型、seam 规则与安全约束见规格全文。`,
      '',
      '| 页面 | 规格章节 | 内容 |',
      '|---|---|---|',
      list,
      '',
    ].join('\n'),
  });
  files.push({
    path: '_meta.json',
    content: `${JSON.stringify(['index', ...CLI_PAGES.map((p) => p.slug)], null, 2)}\n`,
  });
  return files;
}
