import fs from 'node:fs';
import path from 'node:path';

export const WEBSITE_ROOT = path.resolve(import.meta.dirname, '..');
export const SITE_DOCS = path.join(WEBSITE_ROOT, 'public-guide');

export function listFiles(dir: string): string[] {
  if (!fs.existsSync(dir)) return [];
  const out: string[] = [];
  const walk = (current: string) => {
    for (const entry of fs.readdirSync(current, { withFileTypes: true })) {
      const full = path.join(current, entry.name);
      if (entry.isDirectory()) walk(full);
      else out.push(path.relative(dir, full).split(path.sep).join('/'));
    }
  };
  walk(dir);
  return out.sort();
}

/** 拆出 YAML frontmatter（首行 --- 到下一个 ---），没有则 frontmatter 为空串。 */
export function splitFrontmatter(markdown: string): { frontmatter: string; body: string } {
  const m = /^---\n([\s\S]*?)\n---\n?/.exec(markdown);
  if (!m) return { frontmatter: '', body: markdown };
  return { frontmatter: m[1] ?? '', body: markdown.slice(m[0].length) };
}

export type FrontmatterValue = string | string[];

/**
 * 解析 frontmatter 的 YAML 子集：
 * `key: 标量`、`key: [a, b]`、`key:` 加缩进的 `- 项` 列表、双引号（JSON）与单引号字符串、# 注释。
 * 嵌套映射、多行标量、锚点等其它写法一律抛错，提示改成上述形式。
 */
export function parseFrontmatter(frontmatter: string): Record<string, FrontmatterValue> {
  const data: Record<string, FrontmatterValue> = {};
  const lines = frontmatter.split('\n');
  for (let i = 0; i < lines.length; i++) {
    const line = lines[i] ?? '';
    if (line.trim() === '' || line.trimStart().startsWith('#')) continue;
    if (/^[ \t]/.test(line)) throw new Error(`frontmatter 意外的缩进行：${line.trim()}`);
    const m = /^([A-Za-z_][\w-]*):(?:\s+(.*))?$/.exec(line);
    if (!m) throw new Error(`frontmatter 不是 key: value 形式：${line}`);
    const key = m[1] ?? '';
    let raw = (m[2] ?? '').trim();
    if (key in data) throw new Error(`frontmatter 字段重复：${key}`);
    if (raw.startsWith('#')) raw = '';
    if (raw === '') {
      const items: string[] = [];
      while (i + 1 < lines.length && /^[ \t]+-\s/.test(lines[i + 1] ?? '')) {
        i++;
        items.push(frontmatterScalar((lines[i] ?? '').trim().slice(2)));
      }
      data[key] = items.length > 0 ? items : '';
    } else if (raw.startsWith('[')) {
      if (!raw.endsWith(']')) throw new Error(`frontmatter 列表要写在一行内：${key}`);
      data[key] = frontmatterInlineList(raw.slice(1, -1));
    } else {
      data[key] = frontmatterScalar(raw);
    }
  }
  return data;
}

function frontmatterScalar(raw: string): string {
  const value = raw.trim();
  if (value.startsWith('"')) {
    const parsed: unknown = JSON.parse(value);
    if (typeof parsed !== 'string') throw new Error(`frontmatter 双引号里只能是字符串：${value}`);
    return parsed;
  }
  if (value.startsWith("'")) {
    if (value.length < 2 || !value.endsWith("'")) throw new Error(`frontmatter 单引号字符串不合法：${value}`);
    return value.slice(1, -1).replace(/''/g, "'");
  }
  if (/^[{&*|>]/.test(value)) throw new Error(`frontmatter 不支持的写法：${value}`);
  return value;
}

function frontmatterInlineList(inner: string): string[] {
  const items: string[] = [];
  let buffer = '';
  let quote: string | null = null;
  for (const ch of inner) {
    if (quote) {
      buffer += ch;
      if (ch === quote) quote = null;
    } else if (ch === '"' || ch === "'") {
      quote = ch;
      buffer += ch;
    } else if (ch === ',') {
      items.push(frontmatterScalar(buffer));
      buffer = '';
    } else {
      buffer += ch;
    }
  }
  if (buffer.trim() !== '' || items.length > 0) items.push(frontmatterScalar(buffer));
  return items.filter((item) => item !== '');
}
