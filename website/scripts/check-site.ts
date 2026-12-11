// 公开指南只收录编入侧栏的 Markdown。检查最终文件，避免旧页面或生成资源进入发布分支。
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { SITE_DOCS, WEBSITE_ROOT, listFiles } from './repo.ts';
import { pageRoute, routeHtml, routeMd, sha256, type KbIndex } from './build-kb-index.ts';
import { quickstartBookmarks } from './redirects.ts';

type SidebarEntry = { type: 'file'; name: string } | { type: 'section-header'; label: string };
interface SearchEntry { routePath: string }

const sensitiveText: Array<[string, RegExp]> = [
  ['产品环境标识', /\bjiangxin-(?:prod(?:-qd)?|staging)\b/i],
  ['内部文档链接', /\/(?:design\/(?:adr|prd|ops|research)|ops\/|marketplace\/)/i],
  ['内部主机地址', /\b(?:10(?:\.\d{1,3}){3}|192\.168(?:\.\d{1,3}){2}|172\.(?:1[6-9]|2\d|3[01])(?:\.\d{1,3}){2})\b|(?:\.svc\.cluster\.local|\.deepsingularity\.(?:com\.)?cn)\b/i],
  ['本地文件地址', /file:\/\/\/(?:Users|home|private|tmp|github|workspace)\//i],
  ['用户目录', /\/(?:Users|home)\/[\w.-]+\/(?:project|prd|\.ssh|\.kube)\//],
  ['凭据', /-----BEGIN (?:[A-Z ]+ )?PRIVATE KEY-----|\b(?:gh[pousr]_[A-Za-z0-9]{30,}|github_pat_[A-Za-z0-9_]{40,}|AKIA[A-Z0-9]{16})\b/],
];

export function checkPublicText(file: string, text: string) {
  for (const [label, pattern] of sensitiveText) {
    assert.ok(!pattern.test(text), `${file} 含有${label}`);
  }
}

export function checkGuideSources() {
  const meta: Array<string | SidebarEntry> = JSON.parse(fs.readFileSync(path.join(SITE_DOCS, '_meta.json'), 'utf8'));
  const routes = new Set(['/']);
  for (const entry of meta) {
    if (typeof entry !== 'string' && entry.type === 'section-header') {
      assert.ok(entry.label.trim(), '侧栏分组必须有标题');
      continue;
    }
    const name = typeof entry === 'string' ? entry : entry.name;
    assert.match(name, /^[a-z][a-z0-9-]*$/);
    routes.add(pageRoute(`${name}.md`));
  }
  const sourceFiles = new Set(['_meta.json', '_nav.json', ...[...routes].map(routeMd)]);
  assert.deepEqual(new Set(listFiles(SITE_DOCS)), sourceFiles, '公开指南目录应仅包含登记的页面与导航');
  for (const source of sourceFiles) {
    assert.ok(fs.lstatSync(path.join(SITE_DOCS, source)).isFile(), `公开文件不能是符号链接：${source}`);
  }

  return routes;
}

export function checkSite() {
  const routes = checkGuideSources();
  const output = path.join(WEBSITE_ROOT, 'doc_build');
  const read = (file: string) => fs.readFileSync(path.join(output, file), 'utf8');
  const files = listFiles(output);
  const outputFiles = new Set(files);
  const expected = new Set(['404.html', 'llms.txt', 'llms-full.txt', 'sitemap.xml', 'kb-index.json', 'kun-docs.py', ...quickstartBookmarks]);
  for (const route of routes) {
    expected.add(routeHtml(route));
    expected.add(routeMd(route));
  }
  const publicFiles = files.filter(file => !file.startsWith('static/'));
  assert.deepEqual(new Set(publicFiles), expected, '发布目录含有未登记的内容或缺少指南文件');
  for (const file of files) {
    if (file.startsWith('static/')) {
      const publicAsset = /^static\/(?:js\/(?:async\/)?[\w.-]+\.[a-f0-9]+\.js(?:\.LICENSE\.txt)?|css\/[\w.-]+\.[a-f0-9]+\.css|search_index\.zh\.[a-f0-9]+\.json)$/;
      assert.match(file, publicAsset, `未知静态资源：${file}`);
    }
    checkPublicText(file, read(file));
  }

  const kb: KbIndex = JSON.parse(read('kb-index.json'));
  assert.deepEqual(new Set(kb.pages.map(page => page.route)), routes, '知识库收录与侧栏不一致');
  const markdownUrls = new Set(kb.pages.map(page => `${kb.siteUrl}${page.md}`));
  const llms = read('llms.txt');
  const listedUrls = [...llms.matchAll(/^- \[[^\]]+\]\(([^)]+)\)/gm)].map(match => match[1]);
  const agentSection = llms.split('## 供 AI 编程助手使用\n')[1]?.split('\n## ')[0];
  for (const name of ['for-agents', 'design', 'llms', 'mcp', 'cli']) {
    assert.ok(agentSection?.includes(`(${kb.siteUrl}${kb.base}${name}.md)`), `LLMs.txt 的 Agent 入口缺少 ${name}`);
  }
  const fullUrls = [...read('llms-full.txt').matchAll(/^url: (\S+)$/gm)].map(match => match[1]);
  assert.deepEqual(new Set(listedUrls), markdownUrls, 'Markdown 目录与知识库不一致');
  assert.deepEqual(new Set(fullUrls), markdownUrls, '全文收录与知识库不一致');
  for (const page of kb.pages) {
    assert.equal(page.sha256, sha256(read(routeMd(page.route))));
    const html = read(routeHtml(page.route));
    for (const match of html.matchAll(/(?:href|src)="(\/(?!\/)[^"?#]*)(?:[?#][^"]*)?"/g)) {
      const target = match[1]!;
      assert.ok(target.startsWith(kb.base), `${page.route} 的站内地址缺少部署前缀：${target}`);
      const relative = target.slice(kb.base.length);
      const file = !relative || relative.endsWith('/') ? `${relative}index.html` : relative;
      assert.ok(outputFiles.has(file), `${page.route} 的链接没有对应产物：${target}`);
    }
  }
  const searchFiles = files.filter(file => /^static\/search_index\..+\.json$/.test(file));
  assert.equal(searchFiles.length, 1, '缺少中文搜索索引或存在过期索引');
  const search: SearchEntry[] = JSON.parse(read(searchFiles[0]!));
  assert.deepEqual(new Set(search.map(page => page.routePath)), routes, '搜索索引收录与侧栏不一致');
  console.log(`公开指南产物检查通过，共 ${routes.size} 页。`);
}

if (import.meta.filename === process.argv[1]) {
  if (process.argv.includes('--source')) checkGuideSources();
  else checkSite();
}
