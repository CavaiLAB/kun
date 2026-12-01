import fs from 'node:fs';
import path from 'node:path';
import { WEBSITE_ROOT } from './repo.ts';

export const quickstartBookmarks = ['sdk/kun/getting-started.html', 'start/guides/index.html'];

if (import.meta.filename === process.argv[1]) {
  const root = path.join(WEBSITE_ROOT, 'doc_build');
  for (const bookmark of quickstartBookmarks) {
    const target = path.posix.relative(path.posix.dirname(bookmark), 'getting-started.html');
    const html = `<!doctype html><html lang="zh"><head><meta charset="utf-8"><meta name="robots" content="noindex"><meta http-equiv="refresh" content="0;url=${target}"><title>Kun 快速开始</title></head><body><a href="${target}">前往快速开始</a></body></html>\n`;
    const file = path.join(root, bookmark);
    fs.mkdirSync(path.dirname(file), { recursive: true });
    fs.writeFileSync(file, html);
  }
}
