import path from 'node:path';
import { createRequire } from 'node:module';
import { defineConfig } from '@rspress/core';
import { rehypeAccessibleAnchors } from './scripts/rehype-a11y.ts';
import { DEFAULT_SITE_URL, REPO_URL } from './theme/site.ts';

// 本地搜索使用同步 Document 索引。compact 构建省去会内嵌构建机路径的 Worker 后备地址。
const require = createRequire(import.meta.url);
const searchBundle = path.join(path.dirname(require.resolve('flexsearch')), 'flexsearch.compact.module.min.js');

export default defineConfig({
  root: path.join(import.meta.dirname, 'public-guide'),
  base: process.env.DOCS_BASE ?? '/',
  siteOrigin: DEFAULT_SITE_URL,
  lang: 'zh',
  title: 'Kun 使用指南',
  description: '在 .NET 应用中安装 Kun，处理业务错误、编写请求处理器并接入 ASP.NET Core。',
  logoText: 'Kun 使用指南',
  route: { cleanUrls: false },
  builderConfig: {
    resolve: { alias: { 'flexsearch$': searchBundle } },
    // 同一工作目录可以先构建 PR 子路径再构建正式站，页面链接必须随 base 变更。
    performance: { buildCache: false },
  },
  llms: {
    llmsTxt: ({ title, description, sections, base, siteOrigin }) => {
      // Rspress 的分组会跳过首页，补上实际生成的 index.md。
      const pages = sections.flatMap(section => section.pages);
      const links = (agentSection: boolean) => pages
        .filter(page => (page.frontmatter.section === 'agents') === agentSection)
        .map(page => `- [${page.title}](${page.link}) — ${page.description}`);
      return [
        `# ${title}`, '', `> ${description}`, '', '## 供 AI 编程助手使用', '',
        ...links(true),
        '', '## 使用指南', '',
        `- [框架概览](${siteOrigin}${base}index.md)`,
        ...links(false),
        '',
      ].join('\n');
    },
  },
  markdown: {
    rehypePlugins: [rehypeAccessibleAnchors],
    link: { checkDeadLinks: true },
    shiki: { langs: ['csharp', 'bash', 'json', 'xml', 'python'] },
  },
  themeConfig: {
    socialLinks: [{ icon: 'github', mode: 'link', content: REPO_URL }],
    llmsUI: { viewOptions: ['markdownLink'] },
  },
});
