import crypto from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import { DEFAULT_SITE_URL } from '../theme/site.ts';
import { SITE_DOCS, WEBSITE_ROOT, listFiles, parseFrontmatter, splitFrontmatter, type FrontmatterValue } from './repo.ts';

export const KB_INDEX_VERSION = 1;
export const KB_INDEX_FILE = 'kb-index.json';
export const SITEMAP_FILE = 'sitemap.xml';

export interface KbPage {
  /** 站内路由，首页为 /，其余页面取自指南的文件名。 */
  route: string;
  /** HTML 页面地址（带部署前缀）。 */
  url: string;
  /** 同一页的 Markdown 地址（带部署前缀）；内容由 SSG-MD 在构建期渲染。 */
  md: string;
  /** 源文件（相对 public-guide）。 */
  sourceFile: string;
  title: string;
  description: string;
  project: string;
  part: string;
  audience: string[];
  version?: string;
  source?: string;
  updated: string;
  /** .md 文件内容的 SHA-256（十六进制），变了就是内容变了。 */
  sha256: string;
  bytes: number;
  /** 页面源文件中的元数据。 */
  frontmatter: Record<string, FrontmatterValue>;
}

export interface KbIndex {
  version: number;
  generatedAt: string;
  /** 部署前缀（DOCS_BASE），正式站点为 /，PR 预览为 /pr-preview/pr-<n>/。 */
  base: string;
  /** 站点入口，与 base 拼成绝对地址；sitemap.xml 用它。 */
  siteUrl: string;
  kunVersion: string;
  pages: KbPage[];
}

/** 页面源文件 → 路由：index 文件对应目录路由（以 / 结尾），其余去掉扩展名。 */
export function pageRoute(sourceFile: string): string {
  const noExt = sourceFile.replace(/\.(md|mdx)$/, '');
  if (noExt === 'index') return '/';
  if (noExt.endsWith('/index')) return `/${noExt.slice(0, -'index'.length)}`;
  return `/${noExt}`;
}

/** 路由 → 产物里的 HTML 相对路径。 */
export function routeHtml(route: string): string {
  return routeFile(route, 'html');
}

/** 路由 → 产物里的 Markdown 相对路径（与 Rspress SSG-MD 的命名一致）。 */
export function routeMd(route: string): string {
  return routeFile(route, 'md');
}

function routeFile(route: string, ext: string): string {
  if (route === '/') return `index.${ext}`;
  const rel = route.replace(/^\//, '');
  return rel.endsWith('/') ? `${rel}index.${ext}` : `${rel}.${ext}`;
}

/** public-guide 下会成为页面的源文件：.md / .mdx，排除 public/ 与下划线开头的目录或文件。 */
export function listPageSources(siteDocs: string = SITE_DOCS): string[] {
  return listFiles(siteDocs).filter((rel) => /\.(md|mdx)$/.test(rel) && !rel.startsWith('public/') && !rel.split('/').some((seg) => seg.startsWith('_')));
}

export function sha256(content: string): string {
  return crypto.createHash('sha256').update(content, 'utf8').digest('hex');
}

export interface BuildOptions {
  siteDocs: string;
  outDir: string;
  base: string;
  siteUrl: string;
  kunVersion: string;
  now?: Date;
}

/** 拼出索引；错误（缺 .md、frontmatter 不合法、产物里有没来源的 .md）收集在 errors 里，不抛。 */
export function buildKbIndex(options: BuildOptions): { index: KbIndex; errors: string[] } {
  const { siteDocs, outDir, base, siteUrl, kunVersion } = options;
  const errors: string[] = [];
  const pages: KbPage[] = [];
  const known = new Set<string>();
  for (const sourceFile of listPageSources(siteDocs)) {
    const route = pageRoute(sourceFile);
    const mdRel = routeMd(route);
    const htmlRel = routeHtml(route);
    known.add(mdRel);
    const { frontmatter } = splitFrontmatter(fs.readFileSync(path.join(siteDocs, sourceFile), 'utf8'));
    let data: Record<string, FrontmatterValue>;
    try {
      data = parseFrontmatter(frontmatter);
    } catch (error) {
      errors.push(`${sourceFile}：${error instanceof Error ? error.message : String(error)}`);
      continue;
    }
    const mdPath = path.join(outDir, mdRel);
    if (!fs.existsSync(mdPath)) {
      errors.push(`${sourceFile}：产物里没有 ${mdRel}（SSG-MD 未生成这一页）`);
      continue;
    }
    if (!fs.existsSync(path.join(outDir, htmlRel))) errors.push(`${sourceFile}：产物里没有 ${htmlRel}`);
    const md = fs.readFileSync(mdPath, 'utf8');
    const scalar = (key: string): string => {
      const value = data[key];
      return typeof value === 'string' ? value : '';
    };
    for (const key of ['title', 'description', 'updated']) {
      if (!scalar(key)) errors.push(`${sourceFile}：frontmatter 缺少 ${key}`);
    }
    const page: KbPage = {
      route,
      url: `${base}${htmlRel}`,
      md: `${base}${mdRel}`,
      sourceFile,
      title: scalar('title'),
      description: scalar('description'),
      project: 'kun',
      part: 'guide',
      audience: ['developer', 'agent'],
      updated: scalar('updated'),
      sha256: sha256(md),
      bytes: Buffer.byteLength(md, 'utf8'),
      frontmatter: data,
    };
    if (scalar('version')) page.version = scalar('version');
    if (scalar('source')) page.source = scalar('source');
    pages.push(page);
  }
  for (const rel of listFiles(outDir)) {
    if (rel.endsWith('.md') && !known.has(rel)) errors.push(`产物里的 ${rel} 没有对应的页面源文件`);
  }
  pages.sort((a, b) => a.route.localeCompare(b.route));
  const generatedAt = (options.now ?? new Date()).toISOString();
  return { index: { version: KB_INDEX_VERSION, generatedAt, base, siteUrl, kunVersion, pages }, errors };
}

/** 页面的绝对地址：siteUrl + base + 路由（首页为 siteUrl + base）。 */
export function absoluteUrl(index: Pick<KbIndex, 'siteUrl' | 'base'>, route: string): string {
  return `${index.siteUrl.replace(/\/$/, '')}${index.base}${route === '/' ? '' : route.replace(/^\//, '')}`;
}

/** sitemap.xml：loc 为路由的绝对地址（不带 .html，服务器会补），lastmod 取 frontmatter 的 updated。 */
export function sitemapXml(index: KbIndex): string {
  const escape = (text: string) => text.replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;');
  const urls = index.pages.map((page) => {
    const priority = page.route === '/' ? '1.0' : '0.5';
    return `<url><loc>${escape(absoluteUrl(index, page.route))}</loc><lastmod>${escape(page.updated)}</lastmod><priority>${priority}</priority></url>`;
  });
  return `<?xml version="1.0" encoding="UTF-8"?>\n<urlset xmlns="http://www.sitemaps.org/schemas/sitemap/0.9">\n${urls.join('\n')}\n</urlset>\n`;
}

export function writeKbIndex(outDir: string, index: KbIndex): void {
  fs.writeFileSync(path.join(outDir, KB_INDEX_FILE), `${JSON.stringify(index, null, 2)}\n`);
  fs.writeFileSync(path.join(outDir, SITEMAP_FILE), sitemapXml(index));
}

/** 把与本次索引对应的 Markdown 放进下载脚本，离线查询与线上页面使用同一份正文。 */
export function writeAgentTool(outDir: string, index: KbIndex): void {
  const pages = index.pages.map(({ route, title, description, url }) => ({
    route, title, description,
    url: new URL(url, index.siteUrl).href,
    markdown: fs.readFileSync(path.join(outDir, routeMd(route)), 'utf8'),
  }));
  const template = fs.readFileSync(path.join(WEBSITE_ROOT, 'agent/kun-docs.py'), 'utf8');
  const marker = /^GUIDE = None  # EMBED_PUBLIC_GUIDE$/gm;
  if ([...template.matchAll(marker)].length !== 1) throw new Error('工具模板必须有且只有一个指南快照占位行');
  // 外层编码把完整 JSON 放入 Python 字符串字面量，正文里的换行与引号均保留。
  const snapshot = JSON.stringify(JSON.stringify({ version: index.kunVersion, pages }));
  fs.writeFileSync(path.join(outDir, 'kun-docs.py'), template.replace(marker, () => `GUIDE = json.loads(${snapshot})`));
}

if (import.meta.filename === process.argv[1]) {
  const outDir = path.join(WEBSITE_ROOT, 'doc_build');
  if (!fs.existsSync(outDir)) {
    console.error(`没有构建产物：${outDir}（先运行 rspress build）`);
    process.exit(1);
  }
  const quickstart = fs.readFileSync(path.join(SITE_DOCS, 'getting-started.md'), 'utf8');
  const { frontmatter, body } = splitFrontmatter(quickstart);
  const kunVersion = parseFrontmatter(frontmatter).version;
  const installedVersion = /^dotnet add package Kun\.Core --version (\S+)$/m.exec(body)?.[1];
  if (typeof kunVersion !== 'string' || !installedVersion || installedVersion !== kunVersion) {
    throw new Error('快速开始的 version 元数据应与正文的 Kun.Core 安装版本一致');
  }
  const { index, errors } = buildKbIndex({
    siteDocs: SITE_DOCS,
    outDir,
    base: process.env.DOCS_BASE ?? '/',
    siteUrl: DEFAULT_SITE_URL,
    kunVersion,
  });
  if (errors.length > 0) {
    console.error(errors.join('\n'));
    process.exit(1);
  }
  writeKbIndex(outDir, index);
  writeAgentTool(outDir, index);
  console.log(`知识库索引：${index.pages.length} 页 → ${KB_INDEX_FILE}、${SITEMAP_FILE}`);
}
